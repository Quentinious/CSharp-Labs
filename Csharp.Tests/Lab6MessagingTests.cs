using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Lab5.Contracts;
using Lab6.Messaging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Csharp.Tests;

public sealed class Lab6MessageContractTests
{
    private static readonly Guid SemesterId = Guid.Parse("433d1f38-1a7e-4878-9cdc-b061cd42ca37");

    [Fact]
    public void LessonRecorded_RoundTripsExistingOutcome()
    {
        var message = new LessonRecorded(SemesterId, 0, new LessonOutcome(Subject.Physics, false, true));
        string json = JsonSerializer.Serialize(message, JsonSerializerOptions.Web);

        using var document = JsonDocument.Parse(json);
        var outcome = document.RootElement.GetProperty("outcome");
        Assert.Equal("Physics", outcome.GetProperty("subject").GetString());
        Assert.False(outcome.TryGetProperty("causesExpulsion", out _));
        Assert.False(document.RootElement.TryGetProperty("messageId", out _));

        var restored = Assert.IsType<LessonRecorded>(
            JsonSerializer.Deserialize<LessonRecorded>(json, JsonSerializerOptions.Web));
        Assert.Equal(message, restored);
        Assert.True(restored.Outcome.CausesExpulsion);
        Assert.Equal($"lesson-recorded:{SemesterId:D}:0:Physics", restored.MessageId);
        Assert.NotEqual(message.MessageId, (message with { Outcome = message.Outcome with { Subject = Subject.English } }).MessageId);
    }

    [Fact]
    public void DayCompleted_RoundTripsLastDayAndUsesSemesterQueue()
    {
        var message = new DayCompleted(SemesterId, SemesterRoutes.SemesterDays - 1);
        string json = JsonSerializer.Serialize(message, JsonSerializerOptions.Web);
        var restored = JsonSerializer.Deserialize<DayCompleted>(json, JsonSerializerOptions.Web);

        Assert.Equal(message, restored);
        Assert.Equal($"day-completed:{SemesterId:D}:99", restored!.MessageId);
        Assert.DoesNotContain("messageId", json);
        Assert.Equal($"lab6.day-completed.{SemesterId:D}", RabbitMqTransport.DayCompletedQueue(SemesterId));
        Assert.Throws<ArgumentException>(() => RabbitMqTransport.DayCompletedQueue(Guid.Empty));
    }

    [Theory]
    [InlineData("semesterId", false)]
    [InlineData("day", false)]
    [InlineData("outcome", false)]
    [InlineData("subject", true)]
    [InlineData("attended", true)]
    [InlineData("asked", true)]
    public void LessonRecorded_RejectsMissingField(string field, bool insideOutcome)
    {
        var message = new LessonRecorded(SemesterId, 0, new LessonOutcome(Subject.Calculus, false, false));
        var json = JsonSerializer.SerializeToNode(message, JsonSerializerOptions.Web)!.AsObject();
        var fields = insideOutcome ? json["outcome"]!.AsObject() : json;
        Assert.True(fields.Remove(field));

        Assert.Throws<JsonException>(() => json.Deserialize<LessonRecorded>(JsonSerializerOptions.Web));
    }

    [Theory]
    [InlineData("semesterId")]
    [InlineData("day")]
    public void DayCompleted_RejectsMissingField(string field)
    {
        var json = JsonSerializer.SerializeToNode(new DayCompleted(SemesterId, 0), JsonSerializerOptions.Web)!.AsObject();
        Assert.True(json.Remove(field));

        Assert.Throws<JsonException>(() => json.Deserialize<DayCompleted>(JsonSerializerOptions.Web));
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000", 0)]
    [InlineData("433d1f38-1a7e-4878-9cdc-b061cd42ca37", -1)]
    [InlineData("433d1f38-1a7e-4878-9cdc-b061cd42ca37", 100)]
    public void BothContracts_RejectInvalidSemesterOrDay(string id, int day)
    {
        string json = $$"""
            {
                "semesterId": "{{id}}",
                "day": {{day}},
                "outcome": {"subject":"Physics","attended":true,"asked":false}
            }
            """;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LessonRecorded>(json, JsonSerializerOptions.Web));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DayCompleted>(json, JsonSerializerOptions.Web));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"subject":"Unknown","attended":true,"asked":false}""")]
    [InlineData("""{"subject":81,"attended":true,"asked":false}""")]
    public void LessonRecorded_RejectsInvalidOutcome(string outcome)
    {
        string json = $$"""
            {
                "semesterId": "{{SemesterId:D}}",
                "day": 0,
                "outcome": {{outcome}}
            }
            """;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LessonRecorded>(json, JsonSerializerOptions.Web));
    }
}

internal sealed class RabbitMqFactAttribute : FactAttribute
{
    public RabbitMqFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("LAB6_TEST_RABBITMQ") != "1")
        {
            Skip = "Для сценариев с RabbitMQ задайте LAB6_TEST_RABBITMQ=1 и учётные данные брокера.";
        }
    }
}

public sealed class Lab6MessagingTests : IAsyncLifetime
{
    private readonly string _queue = $"lab6.test.{Guid.NewGuid():N}";
    private readonly CancellationTokenSource _deadline = new(
        Debugger.IsAttached ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(20));
    private RabbitMqOptions _options = null!;
    private RabbitMqTransport _transport = null!;
    private IConnection _inspectionConnection = null!;
    private IChannel _inspectionChannel = null!;

    public async Task InitializeAsync()
    {
        var options = ReadRabbitOptions();
        var factory = new ConnectionFactory
        {
            HostName = options.HostName,
            Port = options.Port,
            VirtualHost = options.VirtualHost,
            UserName = options.UserName,
            Password = options.Password,
            AutomaticRecoveryEnabled = false
        };

        _inspectionConnection = await factory.CreateConnectionAsync(_deadline.Token);
        _inspectionChannel = await _inspectionConnection.CreateChannelAsync(cancellationToken: _deadline.Token);
        _transport = await RabbitMqTransport.ConnectAsync(options, _deadline.Token);
        await _transport.DeclareQueueAsync(_queue, _deadline.Token);
        _options = options;
    }

    [RabbitMqFact]
    public async Task Publish_ConfirmsPersistentJsonWithStableMessageIdInDurableQueue()
    {
        var message = new LessonRecorded(Guid.NewGuid(), 2, new LessonOutcome(Subject.Programming, true, false));
        await Task.WhenAll(
            _transport.PublishAsync(_queue, message, _deadline.Token),
            _transport.PublishAsync(_queue, message with { }, _deadline.Token));

        var queue = await _inspectionChannel.QueueDeclarePassiveAsync(_queue, _deadline.Token);
        Assert.Equal(2u, queue.MessageCount);

        await using var checkDurability = await _inspectionConnection.CreateChannelAsync(cancellationToken: _deadline.Token);
        var mismatch = await Assert.ThrowsAnyAsync<OperationInterruptedException>(() => checkDurability.QueueDeclareAsync(
            _queue, durable: false, exclusive: false, autoDelete: false, cancellationToken: _deadline.Token));
        Assert.Equal((ushort)406, mismatch.ShutdownReason?.ReplyCode);

        for (int i = 0; i < 2; i++)
        {
            var delivery = Assert.IsType<BasicGetResult>(await ReadDeliveryAsync());
            Assert.Equal("application/json", delivery.BasicProperties.ContentType);
            Assert.True(delivery.BasicProperties.Persistent);
            Assert.Equal(message.MessageId, delivery.BasicProperties.MessageId);
            Assert.Equal(message, JsonSerializer.Deserialize<LessonRecorded>(delivery.Body.Span, JsonSerializerOptions.Web));
        }
    }

    [RabbitMqFact]
    public async Task Consume_AcknowledgesProcessedDeliveryAndRequeuesUnackedDeliveryOnCancellation()
    {
        var first = new DayCompleted(Guid.NewGuid(), 0);
        var second = first with { Day = 1 };
        await _transport.PublishAsync(_queue, first, _deadline.Token);
        await _transport.PublishAsync(_queue, second, _deadline.Token);
        var firstDelivery = new TaskCompletionSource<DayCompleted>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDelivery = new TaskCompletionSource<DayCompleted>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_deadline.Token);

        var subscription = _transport.ConsumeAsync<DayCompleted>(_queue, async (message, cancellationToken) =>
        {
            if (message.Day == first.Day)
            {
                firstDelivery.TrySetResult(message);
                await allowFirstAck.Task.WaitAsync(cancellationToken);
                return;
            }

            secondDelivery.TrySetResult(message);
            await holdSecond.Task.WaitAsync(cancellationToken);
        }, stop.Token);

        try
        {
            Assert.Equal(first, await firstDelivery.Task.WaitAsync(_deadline.Token));
            var waiting = await _inspectionChannel.QueueDeclarePassiveAsync(_queue, _deadline.Token);
            Assert.Equal(1u, waiting.MessageCount);
            allowFirstAck.SetResult();
            Assert.Equal(second, await secondDelivery.Task.WaitAsync(_deadline.Token));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscription);
        }

        var remaining = Assert.IsType<BasicGetResult>(await ReadDeliveryAsync());
        Assert.Equal(second.MessageId, remaining.BasicProperties.MessageId);
        Assert.True(remaining.Redelivered);
        Assert.Null(await ReadDeliveryAsync());
    }

    [RabbitMqFact]
    public async Task Consume_OnTransientErrorEndsSubscriptionAndReturnsUnackedDelivery()
    {
        var message = new DayCompleted(Guid.NewGuid(), 3);
        await _transport.PublishAsync(_queue, message, _deadline.Token);
        var error = new IOException("Временная ошибка тестового обработчика.");

        var failure = await Assert.ThrowsAsync<IOException>(() => _transport.ConsumeAsync<DayCompleted>(
            _queue, (_, _) => Task.FromException(error), _deadline.Token));

        Assert.Same(error, failure);
        var deliveredAgain = Assert.IsType<BasicGetResult>(await ReadDeliveryAsync());
        Assert.Equal(message.MessageId, deliveredAgain.BasicProperties.MessageId);
        Assert.True(deliveredAgain.Redelivered);
    }

    [RabbitMqFact]
    public async Task Consume_RejectsMalformedAndInvalidMessagesWithoutRequeue()
    {
        var rejected = new DayCompleted(Guid.NewGuid(), 0);
        var valid = rejected with { Day = 1 };
        var confirms = new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);
        await using (var rawPublisher = await _inspectionConnection.CreateChannelAsync(confirms, _deadline.Token))
        {
            await rawPublisher.BasicPublishAsync("", _queue, mandatory: true,
                new BasicProperties { ContentType = "application/json", Persistent = true }, "{"u8.ToArray(), _deadline.Token);
        }
        await _transport.PublishAsync(_queue, rejected, _deadline.Token);
        await _transport.PublishAsync(_queue, valid, _deadline.Token);
        var accepted = new TaskCompletionSource<DayCompleted>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_deadline.Token);

        var subscription = _transport.ConsumeAsync<DayCompleted>(_queue, async (message, cancellationToken) =>
        {
            if (message.Day == rejected.Day)
            {
                throw new InvalidDataException("Некорректный результат обработки.");
            }

            accepted.TrySetResult(message);
            await hold.Task.WaitAsync(cancellationToken);
        }, stop.Token);

        try
        {
            Assert.Equal(valid, await accepted.Task.WaitAsync(_deadline.Token));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscription);
        }

        var remaining = Assert.IsType<BasicGetResult>(await ReadDeliveryAsync());
        Assert.Equal(valid.MessageId, remaining.BasicProperties.MessageId);
        Assert.Null(await ReadDeliveryAsync());
    }

    [RabbitMqFact]
    public async Task Publish_MandatoryFailsForMissingQueueAndKeepsChannelUsable()
    {
        var message = new DayCompleted(Guid.NewGuid(), 0);
        var error = await Assert.ThrowsAsync<PublishReturnException>(() =>
            _transport.PublishAsync(_queue + ".missing", message, _deadline.Token));
        Assert.True(error.IsReturn);
        Assert.Contains("NO_ROUTE", error.Message);

        await _transport.PublishAsync(_queue, message, _deadline.Token);
        var delivery = Assert.IsType<BasicGetResult>(await ReadDeliveryAsync());
        Assert.Equal(message.MessageId, delivery.BasicProperties.MessageId);
    }

    [RabbitMqFact]
    public async Task Connect_FailsWhenNoBrokerListensOnThePort()
    {
        using var reservedPort = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reservedPort.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)reservedPort.LocalEndPoint!).Port;
        var options = new RabbitMqOptions
        {
            Port = port,
            UserName = "lab6-test",
            Password = Guid.NewGuid().ToString("N")
        };

        var error = await Assert.ThrowsAsync<IOException>(() => RabbitMqTransport.ConnectAsync(options, _deadline.Token));
        Assert.Contains($"127.0.0.1:{port}", error.Message);
        Assert.IsType<BrokerUnreachableException>(error.InnerException);
    }

    [RabbitMqFact]
    public async Task Publish_RespectsCancellationBeforeSendingToLiveBroker()
    {
        var message = new DayCompleted(Guid.NewGuid(), 0);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _transport.PublishAsync(_queue, message, new CancellationToken(canceled: true)));
        Assert.Null(await ReadDeliveryAsync());
    }

    [RabbitMqFact]
    public async Task Publish_CancellationWhileAwaitingConfirmDoesNotReportSuccess()
    {
        await using var relay = new BrokerReplyGate(_options.HostName, _options.Port);
        await using var publisher = await RabbitMqTransport.ConnectAsync(new RabbitMqOptions
        {
            Port = relay.Port,
            VirtualHost = _options.VirtualHost,
            UserName = _options.UserName,
            Password = _options.Password
        }, _deadline.Token);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_deadline.Token);
        var message = new DayCompleted(Guid.NewGuid(), 0);
        relay.PauseReplies();
        try
        {
            var publish = publisher.PublishAsync(_queue, message, cancel.Token);
            await relay.ReplyPaused.WaitAsync(_deadline.Token);
            Assert.False(publish.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish);

            var delivery = Assert.IsType<BasicGetResult>(await ReadDeliveryAsync());
            Assert.Equal(message.MessageId, delivery.BasicProperties.MessageId);
        }
        finally
        {
            relay.ResumeReplies();
        }
    }

    [RabbitMqFact]
    public async Task Dispose_CancelsActiveConsumerAndClosesTheTransport()
    {
        var message = new DayCompleted(Guid.NewGuid(), 0);
        await _transport.PublishAsync(_queue, message, _deadline.Token);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var subscription = _transport.ConsumeAsync<DayCompleted>(_queue, async (_, cancellationToken) =>
        {
            received.TrySetResult();
            await hold.Task.WaitAsync(cancellationToken);
        }, _deadline.Token);

        await received.Task.WaitAsync(_deadline.Token);
        await _transport.DisposeAsync().AsTask().WaitAsync(_deadline.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscription);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => _transport.DeclareQueueAsync(_queue, _deadline.Token));

        var delivery = Assert.IsType<BasicGetResult>(await ReadDeliveryAsync());
        Assert.Equal(message.MessageId, delivery.BasicProperties.MessageId);
        Assert.True(delivery.Redelivered);
    }

    private Task<BasicGetResult?> ReadDeliveryAsync() =>
        _inspectionChannel.BasicGetAsync(_queue, autoAck: true, cancellationToken: _deadline.Token);

    private static string ReadRequiredEnvironmentVariable(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Задайте {name} для тестов RabbitMQ.");

    internal static RabbitMqOptions ReadRabbitOptions() => new()
    {
        HostName = Environment.GetEnvironmentVariable("LAB6_RABBITMQ_HOST") ?? "127.0.0.1",
        Port = int.Parse(Environment.GetEnvironmentVariable("LAB6_RABBITMQ_PORT") ?? "5672", CultureInfo.InvariantCulture),
        VirtualHost = Environment.GetEnvironmentVariable("LAB6_RABBITMQ_VHOST") ?? "/",
        UserName = ReadRequiredEnvironmentVariable("LAB6_RABBITMQ_USERNAME"),
        Password = ReadRequiredEnvironmentVariable("LAB6_RABBITMQ_PASSWORD")
    };

    public async Task DisposeAsync()
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            if (_transport is not null)
            {
                await _transport.DisposeAsync();
            }
        }
        finally
        {
            try
            {
                if (_inspectionChannel is not null)
                {
                    await using var channel = _inspectionChannel;
                    await channel.QueueDeleteAsync(_queue, ifUnused: true, cancellationToken: cleanup.Token);
                }
            }
            finally
            {
                _deadline.Dispose();
                if (_inspectionConnection is not null)
                {
                    await _inspectionConnection.DisposeAsync();
                }
            }
        }
    }

    internal sealed class BrokerReplyGate : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _replyPaused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _relay;
        private volatile bool _pause;

        public BrokerReplyGate(string brokerHost, int brokerPort)
        {
            _listener.Start();
            _relay = RelayAsync(brokerHost, brokerPort);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public Task ReplyPaused => _replyPaused.Task;
        public Task Disconnected => _relay;
        public void PauseReplies() => _pause = true;
        public void ResumeReplies() => _resume.TrySetResult();
        public Task DisconnectAsync() => _stop.CancelAsync();

        private async Task RelayAsync(string brokerHost, int brokerPort)
        {
            using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            using var broker = new TcpClient();
            await broker.ConnectAsync(brokerHost, brokerPort, _stop.Token);
            var requests = client.GetStream().CopyToAsync(broker.GetStream(), _stop.Token);
            var replies = ForwardRepliesAsync(broker.GetStream(), client.GetStream(), _stop.Token);
            await Task.WhenAny(requests, replies);
            await _stop.CancelAsync();
            try
            {
                await Task.WhenAll(requests, replies);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            catch (IOException ex) when (ex.InnerException is SocketException
                { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted })
            {
                // При завершении ретрансляции Windows может закрыть сокет партнёра через reset.
            }
        }

        private async Task ForwardRepliesAsync(Stream source, Stream destination, CancellationToken cancellationToken)
        {
            var buffer = new byte[4096];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) != 0)
            {
                if (_pause)
                {
                    _replyPaused.TrySetResult();
                    await _resume.Task.WaitAsync(cancellationToken);
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _stop.CancelAsync();
                await _relay;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            finally
            {
                _listener.Stop();
                _stop.Dispose();
            }
        }
    }
}
