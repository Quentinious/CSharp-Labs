using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Csharp.Tests.TestDoubles;
using Lab5.Contracts;
using Lab5.Teacher;
using Lab6.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using BrokerReplyGate = Csharp.Tests.Lab6MessagingTests.BrokerReplyGate;
using TeacherHost = Lab5.Teacher.Program;

namespace Csharp.Tests;

public sealed class Lab6TeacherHttpModeTests
{
    [Fact]
    public async Task DefaultHttpModeWorksWithInvalidRabbitMqConfiguration()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var teacher = new Teacher(Subject.Calculus, TeacherRule.DependA, Subject.Physics, Subject.English);
        await using var app = TeacherHost.Build(
            ["--urls", "http://127.0.0.1:0", "--RabbitMq:Port", "0", "--Logging:LogLevel:Default", "Warning"],
            teacher, new SequenceRandomSource());

        await app.StartAsync(deadline.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await client.PostAsJsonAsync(SemesterRoutes.Lesson(Guid.NewGuid(), 0),
            new LessonRequest(false), deadline.Token);

        Assert.Null(app.Services.GetService<LessonPublisher>());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new LessonOutcome(Subject.Calculus, false, false),
            await response.Content.ReadFromJsonAsync<LessonOutcome>(deadline.Token));
    }
}

public sealed class Lab6TeacherTests : IAsyncLifetime
{
    private readonly Lab6TestSchema _storage = new("teacher");
    private readonly string _queue = $"lab6.test.teacher.{Guid.NewGuid():N}";
    private readonly CancellationTokenSource _deadline = new(
        Debugger.IsAttached ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30));
    private RabbitMqOptions _options = null!;
    private IConnection? _inspectionConnection;
    private IChannel _inspectionChannel = null!;

    public async Task InitializeAsync()
    {
        _options = Lab6MessagingTests.ReadRabbitOptions();
        var factory = new ConnectionFactory
        {
            HostName = _options.HostName,
            Port = _options.Port,
            VirtualHost = _options.VirtualHost,
            UserName = _options.UserName,
            Password = _options.Password,
            AutomaticRecoveryEnabled = false
        };
        _inspectionConnection = await factory.CreateConnectionAsync(_deadline.Token);
        _inspectionChannel = await _inspectionConnection.CreateChannelAsync(cancellationToken: _deadline.Token);
    }

    [Lab6HistoryFact]
    public async Task Post_WaitsForBrokerConfirmAndReturnsSameExpulsionOutcomeWithoutHistoryConsumer()
    {
        await using var relay = new BrokerReplyGate(_options.HostName, _options.Port);
        await using var app = BuildTeacher(new SequenceRandomSource(0), relay: relay);
        await app.StartAsync(_deadline.Token);
        using var client = CreateClient(app);
        var id = Guid.NewGuid();

        relay.PauseReplies();
        var pending = PostAsync(client, id, day: 0, attended: false, _deadline.Token);
        LessonRecorded record;
        try
        {
            await relay.ReplyPaused.WaitAsync(_deadline.Token);
            record = await TakeRecordAsync();
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            relay.ResumeReplies();
        }

        using var response = await pending;
        var outcome = await ReadOutcomeAsync(response);
        Assert.Equal(new LessonOutcome(Subject.Calculus, false, true), outcome);
        Assert.True(outcome.CausesExpulsion);
        Assert.Equal(new LessonRecorded(id, 0, outcome), record);
    }

    [Lab6HistoryFact]
    public async Task Post_NoRouteReturns503AndRetryKeepsResultAndMessageId()
    {
        var random = new SequenceRandomSource(0, 1);
        await using var app = BuildTeacher(random);
        await app.StartAsync(_deadline.Token);
        using var client = CreateClient(app);
        var id = Guid.NewGuid();
        await _inspectionChannel.QueueDeleteAsync(_queue, ifUnused: true, cancellationToken: _deadline.Token);

        using var failed = await PostAsync(client, id, day: 0, attended: true, _deadline.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Contains("RabbitMQ не подтвердил", await ReadProblemDetailAsync(failed));

        using var conflict = await PostAsync(client, id, day: 0, attended: false, _deadline.Token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        await _inspectionChannel.QueueDeclareAsync(_queue, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: _deadline.Token);
        using var first = await PostAsync(client, id, day: 0, attended: true, _deadline.Token);
        using var retry = await PostAsync(client, id, day: 0, attended: true, _deadline.Token);
        var firstOutcome = await ReadOutcomeAsync(first);
        Assert.Equal(new LessonOutcome(Subject.Calculus, true, true), firstOutcome);
        Assert.Equal(firstOutcome, await ReadOutcomeAsync(retry));
        var original = await TakeRecordAsync();
        var duplicate = await TakeRecordAsync();
        Assert.Equal(new LessonRecorded(id, 0, firstOutcome), original);
        Assert.Equal(original, duplicate);
        Assert.Equal(original.MessageId, duplicate.MessageId);
        Assert.Equal(1, random.Remaining);
        await AssertQueueIsEmptyAsync();
    }

    [Lab6HistoryFact]
    public async Task Post_ConcurrentConflictingAttendancePublishesOnlyCanonicalResult()
    {
        var random = new SequenceRandomSource(0, 1);
        await using var app = BuildTeacher(random);
        await app.StartAsync(_deadline.Token);
        using var client = CreateClient(app);
        var id = Guid.NewGuid();

        var responses = await Task.WhenAll(
            PostAsync(client, id, day: 0, attended: true, _deadline.Token),
            PostAsync(client, id, day: 0, attended: false, _deadline.Token));
        using var attended = responses[0];
        using var skipped = responses[1];
        var accepted = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        var record = await TakeRecordAsync();
        Assert.Equal(await ReadOutcomeAsync(accepted), record.Outcome);
        Assert.Equal(ReferenceEquals(accepted, attended), record.Outcome.Attended);

        Assert.Equal(1, random.Remaining);
        await AssertQueueIsEmptyAsync();
    }

    [Lab6HistoryFact]
    public async Task Post_ClientCancellationBeforeConfirmPropagatesAndStopClosesConnection()
    {
        var random = new SequenceRandomSource(0, 1);
        await using var relay = new BrokerReplyGate(_options.HostName, _options.Port);
        await using var app = BuildTeacher(random, relay: relay);
        var requestAborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                requestAborted.TrySetResult();
                throw;
            }
        });
        await app.StartAsync(_deadline.Token);
        using var client = CreateClient(app);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_deadline.Token);
        var id = Guid.NewGuid();

        relay.PauseReplies();
        var pending = PostAsync(client, id, day: 0, attended: true, cancel.Token);
        LessonRecorded original;
        try
        {
            await relay.ReplyPaused.WaitAsync(_deadline.Token);
            original = await TakeRecordAsync();
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await requestAborted.Task.WaitAsync(_deadline.Token);
        }
        finally
        {
            relay.ResumeReplies();
        }

        using var retry = await PostAsync(client, id, day: 0, attended: true, _deadline.Token);
        Assert.Equal(original.Outcome, await ReadOutcomeAsync(retry));
        var duplicate = await TakeRecordAsync();
        Assert.Equal(original, duplicate);
        Assert.Equal(original.MessageId, duplicate.MessageId);
        Assert.Equal(1, random.Remaining);

        await app.StopAsync(_deadline.Token);
        await relay.Disconnected.WaitAsync(_deadline.Token);
    }

    [Lab6HistoryFact]
    public async Task Post_ClosedBrokerConnectionReturns503()
    {
        await using var relay = new BrokerReplyGate(_options.HostName, _options.Port);
        await using var app = BuildTeacher(new SequenceRandomSource(0), relay: relay);
        await app.StartAsync(_deadline.Token);
        using var client = CreateClient(app);

        await relay.DisconnectAsync();
        await relay.Disconnected.WaitAsync(_deadline.Token);
        using var response = await PostAsync(client, Guid.NewGuid(), day: 0, attended: true, _deadline.Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("RabbitMQ не подтвердил", await ReadProblemDetailAsync(response));
        await AssertQueueIsEmptyAsync();
    }

    [Lab6HistoryFact]
    public async Task Post_ConfirmTimeoutReturns503EvenWhenMessageReachedQueue()
    {
        await using var relay = new BrokerReplyGate(_options.HostName, _options.Port);
        await using var app = BuildTeacher(new SequenceRandomSource(0), relay: relay);
        await app.StartAsync(_deadline.Token);
        using var client = CreateClient(app);
        var id = Guid.NewGuid();

        relay.PauseReplies();
        try
        {
            var pending = PostAsync(client, id, day: 0, attended: true, _deadline.Token);
            await relay.ReplyPaused.WaitAsync(_deadline.Token);
            Assert.Equal(id, (await TakeRecordAsync()).SemesterId);
            using var response = await pending;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains("RabbitMQ не подтвердил", await ReadProblemDetailAsync(response));
        }
        finally
        {
            relay.ResumeReplies();
        }
    }

    [Lab6HistoryFact]
    public async Task Restart_AfterCommitWithoutRouteRestoresResultAndProfile()
    {
        var id = Guid.NewGuid();
        await using (var first = BuildTeacher(new SequenceRandomSource(0)))
        {
            await first.StartAsync(_deadline.Token);
            using var client = CreateClient(first);
            await _inspectionChannel.QueueDeleteAsync(_queue, ifUnused: true, cancellationToken: _deadline.Token);
            using var response = await PostAsync(client, id, 0, true, _deadline.Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(new LessonOutcome(Subject.Calculus, true, true),
                await first.Services.GetRequiredService<TeacherRepository>().FindAsync(id, 0, _deadline.Token));
            await first.StopAsync(_deadline.Token);
        }

        var random = new SequenceRandomSource(1);
        var differentProfile = new Teacher(Subject.Calculus, TeacherRule.XorAandB, Subject.Calculus, Subject.LinearAlgebra);
        await using var restarted = BuildTeacher(random, differentProfile);
        await restarted.StartAsync(_deadline.Token);
        var profile = restarted.Services.GetRequiredService<TeacherRepository>().Teacher;
        Assert.Equal((TeacherRule.Check50, Subject.Physics, Subject.English), (profile.Rule, profile.DependA, profile.DependB));
        using var resumed = CreateClient(restarted);
        using var conflict = await PostAsync(resumed, id, 0, false, _deadline.Token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var retry = await PostAsync(resumed, id, 0, true, _deadline.Token);
        var answer = await ReadOutcomeAsync(retry);
        Assert.True(answer.Asked);
        Assert.Equal(new LessonRecorded(id, 0, answer), await TakeRecordAsync());
        Assert.Equal(1, random.Remaining);
    }

    [Lab6HistoryFact]
    public async Task Restart_AfterBrokerAcceptedWithoutConfirmRepublishesSameMessage()
    {
        var id = Guid.NewGuid();
        LessonRecorded original;
        await using (var relay = new BrokerReplyGate(_options.HostName, _options.Port))
        await using (var first = BuildTeacher(new SequenceRandomSource(0), relay: relay))
        {
            await first.StartAsync(_deadline.Token);
            using var client = CreateClient(first);
            relay.PauseReplies();
            var pending = PostAsync(client, id, 0, true, _deadline.Token);
            await relay.ReplyPaused.WaitAsync(_deadline.Token);
            original = await TakeRecordAsync();
            await relay.DisconnectAsync();
            using var response = await pending;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            await first.StopAsync(_deadline.Token);
        }

        var random = new SequenceRandomSource(1);
        await using var restarted = BuildTeacher(random);
        await restarted.StartAsync(_deadline.Token);
        using var resumed = CreateClient(restarted);
        using var retry = await PostAsync(resumed, id, 0, true, _deadline.Token);
        Assert.Equal(original.Outcome, await ReadOutcomeAsync(retry));
        var repeated = await TakeRecordAsync();
        Assert.Equal(original, repeated);
        Assert.Equal(original.MessageId, repeated.MessageId);
        Assert.Equal(1, random.Remaining);
    }

    [Lab6HistoryFact]
    public async Task Post_DependentRuleReadsYesterdayOverHttpAndRepublishesCachedOutcome()
    {
        var id = Guid.NewGuid();
        var consultations = new ConcurrentQueue<(Guid Id, int Day, Subject Subject)>();
        var builder = WebApplication.CreateSlimBuilder(
            ["--urls", "http://127.0.0.1:0", "--Logging:LogLevel:Default", "Warning"]);
        await using var history = builder.Build();
        history.MapGet(SemesterRoutes.PreviousRoute, (Guid id, int day, Subject subject) =>
        {
            consultations.Enqueue((id, day, subject));
            return new LessonOutcome(subject, true, subject == Subject.Physics);
        });
        await history.StartAsync(_deadline.Token);
        var teacher = new Teacher(Subject.Calculus, TeacherRule.XorAandB, Subject.Physics, Subject.English);
        await using var app = BuildTeacher(new SequenceRandomSource(), teacher: teacher, historyUrl: history.Urls.Single());
        await app.StartAsync(_deadline.Token);
        using var client = CreateClient(app);

        using var first = await PostAsync(client, id, day: 1, attended: true, _deadline.Token);
        var outcome = await ReadOutcomeAsync(first);
        Assert.Equal(new LessonOutcome(Subject.Calculus, true, true), outcome);
        Assert.Equal(new[] { (id, 1, Subject.Physics), (id, 1, Subject.English) }, consultations.ToArray());

        await history.StopAsync(_deadline.Token);
        using var retry = await PostAsync(client, id, day: 1, attended: true, _deadline.Token);
        Assert.Equal(outcome, await ReadOutcomeAsync(retry));
        var original = await TakeRecordAsync();
        Assert.Equal(new LessonRecorded(id, 1, outcome), original);
        Assert.Equal(original, await TakeRecordAsync());
        await AssertQueueIsEmptyAsync();
    }

    [Lab6HistoryFact]
    public async Task Post_InvalidIdDayOrBodyDoesNotPublish()
    {
        await using var app = BuildTeacher(new SequenceRandomSource());
        await app.StartAsync(_deadline.Token);
        using var client = CreateClient(app);
        var id = Guid.NewGuid();

        using var emptyId = await PostAsync(client, Guid.Empty, day: 0, attended: true, _deadline.Token);
        using var invalidDay = await PostAsync(client, id, day: 100, attended: true, _deadline.Token);
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");
        using var missingAttendance = await client.PostAsync(SemesterRoutes.Lesson(id, 0), body, _deadline.Token);

        Assert.Equal(HttpStatusCode.BadRequest, emptyId.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidDay.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missingAttendance.StatusCode);
        await AssertQueueIsEmptyAsync();
    }

    [Lab6HistoryFact]
    public async Task Startup_UnavailableBrokerFailsWithConnectionDiagnostic()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        await using var app = BuildTeacher(new SequenceRandomSource(), unavailablePort: port);

        var error = await Assert.ThrowsAsync<IOException>(() => app.StartAsync(_deadline.Token));
        Assert.Contains("Не удалось подключиться к RabbitMQ", error.Message);
        Assert.Empty(app.Urls);
    }

    private WebApplication BuildTeacher(SequenceRandomSource random, Teacher? teacher = null, string? historyUrl = null,
        BrokerReplyGate? relay = null, int? unavailablePort = null)
    {
        var host = relay is null && unavailablePort is null ? _options.HostName : "127.0.0.1";
        var port = relay?.Port ?? unavailablePort ?? _options.Port;
        return TeacherHost.Build(
        [
            "--urls", "http://127.0.0.1:0",
            "--Logging:LogLevel:Default", "Critical",
            "--LabMode", "Queues",
            "--ConnectionStrings:Lab6Teacher", _storage.ConnectionString,
            "--HistoryUrl", historyUrl ?? "http://127.0.0.1:5200",
            "--RabbitMq:HostName", host,
            "--RabbitMq:Port", port.ToString(CultureInfo.InvariantCulture),
            "--RabbitMq:VirtualHost", _options.VirtualHost,
            "--RabbitMq:LessonResultsQueue", _queue
        ],
        teacher ?? new Teacher(Subject.Calculus, TeacherRule.Check50, Subject.Physics, Subject.English), random,
        _storage.Name);
    }

    private static HttpClient CreateClient(WebApplication app) => new() { BaseAddress = new Uri(app.Urls.Single()) };

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Guid id, int day, bool attended,
        CancellationToken cancellationToken) =>
        client.PostAsJsonAsync(SemesterRoutes.Lesson(id, day), new LessonRequest(attended), cancellationToken);

    private async Task<LessonOutcome> ReadOutcomeAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<LessonOutcome>(await response.Content.ReadFromJsonAsync<LessonOutcome>(_deadline.Token));
    }

    private async Task<string?> ReadProblemDetailAsync(HttpResponseMessage response)
    {
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(_deadline.Token);
        return problem.GetProperty("detail").GetString();
    }

    private async Task<LessonRecorded> TakeRecordAsync()
    {
        var delivery = Assert.IsType<BasicGetResult>(
            await _inspectionChannel.BasicGetAsync(_queue, autoAck: true, cancellationToken: _deadline.Token));
        var message = Assert.IsType<LessonRecorded>(
            JsonSerializer.Deserialize<LessonRecorded>(delivery.Body.Span, JsonSerializerOptions.Web));
        Assert.Equal(message.MessageId, delivery.BasicProperties.MessageId);
        return message;
    }

    private async Task AssertQueueIsEmptyAsync()
    {
        var queue = await _inspectionChannel.QueueDeclarePassiveAsync(_queue, _deadline.Token);
        Assert.Equal(0u, queue.MessageCount);
    }

    public async Task DisposeAsync()
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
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
            try
            {
                if (_inspectionConnection is not null)
                {
                    await _inspectionConnection.DisposeAsync();
                }
            }
            finally
            {
                await _storage.DisposeAsync();
            }
        }
    }
}
