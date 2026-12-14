using System.Diagnostics;
using Lab5.Contracts;
using Lab6.Messaging;
using RabbitMQ.Client;

namespace Lab5.Student;

internal sealed class DayCompletionConsumer(Guid semesterId, int firstDay = 0) : IAsyncDisposable
{
    public const string ActivitySourceName = "Lab6.Student.Completion";
    private static readonly ActivitySource Activities = new(ActivitySourceName);
    private readonly string _queue = RabbitMqTransport.DayCompletedQueue(semesterId);
    private readonly object _sync = new();
    private readonly TaskCompletionSource<IOException> _subscriptionEnded =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _day = -1;
    private TaskCompletionSource<ActivityContext> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IOException? _subscriptionError;
    private RabbitMqTransport? _transport;
    private CancellationTokenSource? _stop;
    private Task? _subscription;

    public static async Task<DayCompletionConsumer> StartAsync(Guid semesterId, RabbitMqOptions options,
        CancellationToken cancellationToken, int firstDay = 0)
    {
        var consumer = new DayCompletionConsumer(semesterId, firstDay);
        consumer.BeginDay(firstDay);
        var transport = await RabbitMqTransport.ConnectAsync(options, cancellationToken);
        try
        {
            await transport.DeclareQueueAsync(consumer._queue, cancellationToken);
        }
        catch
        {
            await transport.DisposeAsync();
            throw;
        }

        consumer._transport = transport;
        consumer._stop = new CancellationTokenSource();
        consumer._subscription = consumer.ObserveSubscriptionAsync(
            transport.ConsumeAsync<DayCompleted>(consumer._queue, consumer.AcceptAsync, consumer._stop.Token));
        return consumer;
    }

    public void BeginDay(int day)
    {
        lock (_sync)
        {
            if (_subscriptionError is not null)
            {
                throw _subscriptionError;
            }

            if (!SemesterRoutes.IsValid(semesterId, day))
            {
                throw new ArgumentOutOfRangeException(nameof(day));
            }

            // Повтор текущего дня сохраняет уже полученное подтверждение.
            if (day == _day)
            {
                return;
            }

            if (_day < 0 ? day != firstDay : day != _day + 1 || !_completed.Task.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("Сначала дождитесь подтверждения предыдущего дня.");
            }

            _day = day;
            _completed = new TaskCompletionSource<ActivityContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public async Task WaitForDayCompletedAsync(int day, CancellationToken cancellationToken)
    {
        Task<ActivityContext> completed;
        lock (_sync)
        {
            if (_day < 0 || day != _day)
            {
                throw new InvalidOperationException("Можно ожидать подтверждение только текущего дня.");
            }

            completed = _completed.Task;
        }

        using var activity = Activities.StartActivity("WaitForDayCompleted", ActivityKind.Internal,
            Activity.Current?.Context ?? default, new ActivityTagsCollection
            {
                ["semester.id"] = semesterId.ToString("D"),
                ["semester.day"] = day,
                ["messaging.message.id"] = new DayCompleted(semesterId, day).MessageId,
                ["completion.queue"] = _queue
            });
        if (!completed.IsCompleted)
        {
            Console.WriteLine($"Семестр {semesterId}. Ожидание DayCompleted за день {day}.");
        }

        await Task.WhenAny(completed, _subscriptionEnded.Task).WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_subscriptionEnded.Task.IsCompletedSuccessfully)
        {
            throw await _subscriptionEnded.Task;
        }

        var deliveryContext = await completed;
        if (deliveryContext != default)
        {
            activity?.AddLink(new ActivityLink(deliveryContext));
        }
    }

    internal Task AcceptAsync(DayCompleted message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (message.SemesterId != semesterId || !SemesterRoutes.IsValid(message.SemesterId, message.Day) ||
                message.Day > _day)
            {
                var detail = $"Отклонено DayCompleted ({message.SemesterId}, {message.Day}) в {_queue}. Текущий день {_day}.";
                Console.Error.WriteLine(detail);
                throw new InvalidDataException(detail);
            }

            if (message.Day == _day)
            {
                var delivery = Activity.Current;
                var context = delivery?.Source.Name == RabbitMQActivitySource.SubscriberSourceName
                    ? delivery.Context : default;
                _completed.TrySetResult(context);
            }
        }

        return Task.CompletedTask;
    }

    internal async Task ObserveSubscriptionAsync(Task subscription)
    {
        Exception? failure = null;
        try
        {
            await subscription;
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        lock (_sync)
        {
            _subscriptionError = new IOException($"Подписка в очереди {_queue} завершилась. " +
                (failure is null ? "" : $"Причина: {failure.Message}"), failure);
            _subscriptionEnded.TrySetResult(_subscriptionError);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var transport = Interlocked.Exchange(ref _transport, null);
        if (transport is null)
        {
            return;
        }

        try
        {
            await _stop!.CancelAsync();
            await _subscription!;
        }
        finally
        {
            _stop!.Dispose();
            await transport.DisposeAsync();
        }
    }
}
