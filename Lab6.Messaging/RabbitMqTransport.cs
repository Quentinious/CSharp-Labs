using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Lab5.Contracts;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Lab6.Messaging;

public sealed class RabbitMqTransport : IAsyncDisposable
{
    public const string LessonResultsQueue = "lab6.lesson-results";

    private const string JsonContentType = "application/json";
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(10);
    private readonly IConnection _connection;
    private readonly IChannel _publisher;
    private readonly SemaphoreSlim _publisherLock = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationToken _stoppingToken;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;

    private RabbitMqTransport(IConnection connection, IChannel publisher)
    {
        _connection = connection;
        _publisher = publisher;
        _stoppingToken = _stopping.Token;
    }

    public static string DayCompletedQueue(Guid semesterId)
    {
        if (semesterId == Guid.Empty)
        {
            throw new ArgumentException("Укажите идентификатор семестра.", nameof(semesterId));
        }

        return $"lab6.day-completed.{semesterId:D}";
    }

    public static async Task<RabbitMqTransport> ConnectAsync(RabbitMqOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.HostName);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.Port, 65535);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.VirtualHost);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.UserName);
        ArgumentException.ThrowIfNullOrEmpty(options.Password);
        cancellationToken.ThrowIfCancellationRequested();

        var factory = new ConnectionFactory
        {
            HostName = options.HostName,
            Port = options.Port,
            VirtualHost = options.VirtualHost,
            UserName = options.UserName,
            Password = options.Password,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5),
            AutomaticRecoveryEnabled = false,
            ConsumerDispatchConcurrency = 1,
            TracingOptions = new ConnectionTracingOptions
            {
                UsePublisherAsParent = false,
                UseRoutingKeyAsOperationName = false
            }
        };

        IConnection connection;
        try
        {
            connection = await factory.CreateConnectionAsync(cancellationToken);
        }
        catch (BrokerUnreachableException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException($"Не удалось подключиться к RabbitMQ ({options.HostName}:{options.Port}).", ex);
        }

        try
        {
            var channelOptions = new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true);
            var publisher = await connection.CreateChannelAsync(channelOptions, cancellationToken);
            return new RabbitMqTransport(connection, publisher);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task DeclareQueueAsync(string queue, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        using var operation = BeginOperation(cancellationToken);
        await _publisherLock.WaitAsync(operation.Token);
        try
        {
            await _publisher.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
                cancellationToken: operation.Token);
        }
        finally
        {
            _publisherLock.Release();
        }
    }

    public Task PublishAsync(string queue, LessonRecorded message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return PublishJsonAsync(queue, message, message.MessageId, cancellationToken);
    }

    public Task PublishAsync(string queue, DayCompleted message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return PublishJsonAsync(queue, message, message.MessageId, cancellationToken);
    }

    private async Task PublishJsonAsync<T>(string queue, T message, string messageId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        using var operation = BeginOperation(cancellationToken);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web);
        var properties = new BasicProperties
        {
            ContentType = JsonContentType,
            Persistent = true,
            MessageId = messageId
        };

        await _publisherLock.WaitAsync(operation.Token);
        try
        {
            using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
            confirmation.CancelAfter(PublishTimeout);
            await _publisher.BasicPublishAsync("", queue, mandatory: true, properties, body, confirmation.Token);
            Activity.Current?.AddEvent(new ActivityEvent("amqp.publisher_confirmed", tags: new ActivityTagsCollection
            {
                ["messaging.message.id"] = messageId
            }));
        }
        catch (OperationCanceledException ex) when (!operation.IsCancellationRequested)
        {
            Activity.Current?.AddEvent(new ActivityEvent("amqp.publisher_confirm_timeout"));
            throw new TimeoutException($"RabbitMQ не подтвердил публикацию {messageId} в очередь {queue}.", ex);
        }
        finally
        {
            _publisherLock.Release();
        }
    }

    public async Task ConsumeAsync<T>(string queue, Func<T, CancellationToken, Task> handle,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentNullException.ThrowIfNull(handle);
        using var subscription = BeginOperation(cancellationToken);
        await using var channel = await _connection.CreateChannelAsync(cancellationToken: subscription.Token);
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumer = new AsyncEventingBasicConsumer(channel);
        channel.ChannelShutdownAsync += (_, reason) =>
        {
            failure.TrySetResult(new IOException($"Канал очереди {queue} закрыт. Код RabbitMQ {reason.ReplyCode}."));
            return Task.CompletedTask;
        };
        consumer.UnregisteredAsync += (_, _) =>
        {
            failure.TrySetResult(new IOException($"RabbitMQ отменил подписку на очередь {queue}."));
            return Task.CompletedTask;
        };
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            try
            {
                await HandleDeliveryAsync(channel, delivery, handle, subscription.Token);
            }
            catch (Exception ex)
            {
                failure.TrySetResult(ex);
            }
        };

        try
        {
            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, subscription.Token);
            await channel.BasicConsumeAsync(queue, autoAck: false, consumer, subscription.Token);
            var error = await failure.Task.WaitAsync(subscription.Token);
            ExceptionDispatchInfo.Throw(error);
        }
        finally
        {
            await subscription.CancelAsync();
        }
    }

    private static async Task HandleDeliveryAsync<T>(IChannel channel, BasicDeliverEventArgs delivery,
        Func<T, CancellationToken, Task> handle, CancellationToken cancellationToken) where T : class
    {
        var activity = Activity.Current;
        if (activity?.Source.Name != RabbitMQActivitySource.SubscriberSourceName)
        {
            activity = null;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = ReadMessage<T>(delivery);
            if (activity?.IsAllDataRequested == true)
            {
                if (message is LessonRecorded lesson)
                {
                    activity.SetTag("semester.id", lesson.SemesterId.ToString("D"));
                    activity.SetTag("semester.day", lesson.Day);
                    activity.SetTag("lesson.subject", lesson.Outcome.Subject.ToString());
                }
                else if (message is DayCompleted day)
                {
                    activity.SetTag("semester.id", day.SemesterId.ToString("D"));
                    activity.SetTag("semester.day", day.Day);
                }
            }

            await handle(message, cancellationToken);
        }
        catch (InvalidDataException)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, cancellationToken);
            activity?.AddEvent(new ActivityEvent("amqp.nack"));
            return;
        }

        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken);
        activity?.AddEvent(new ActivityEvent("amqp.ack"));
    }

    private static T ReadMessage<T>(BasicDeliverEventArgs delivery) where T : class
    {
        if (!string.Equals(delivery.BasicProperties.ContentType, JsonContentType, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Ожидалось сообщение с content type application/json.");
        }

        try
        {
            return JsonSerializer.Deserialize<T>(delivery.Body.Span, JsonSerializerOptions.Web)
                   ?? throw new InvalidDataException("Сообщение содержит JSON null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Некорректный JSON сообщения.", ex);
        }
    }

    private CancellationTokenSource BeginOperation(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_stoppingToken.IsCancellationRequested, this);
        cancellationToken.ThrowIfCancellationRequested();
        return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stoppingToken);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await _stopping.CancelAsync();
        }
        finally
        {
            await _publisherLock.WaitAsync();
            try
            {
                await _publisher.DisposeAsync();
            }
            finally
            {
                _publisherLock.Release();
                _stopping.Dispose();
                await _connection.DisposeAsync();
            }
        }
    }
}
