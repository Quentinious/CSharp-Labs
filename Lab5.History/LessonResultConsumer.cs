using System.Diagnostics;
using System.Net.Sockets;
using Lab5.Contracts;
using Lab6.Messaging;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Lab5.History;

internal sealed class LessonResultConsumer(
    HistoryRepository repository,
    RabbitMqOptions options,
    string queue,
    ILogger<LessonResultConsumer> logger) : BackgroundService
{
    public const string ActivitySourceName = "Lab6.History.Consumer";
    private static readonly ActivitySource Activities = new(ActivitySourceName);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var schemaReady = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!schemaReady)
                {
                    await repository.InitializeAsync(stoppingToken);
                    schemaReady = true;
                }

                await using var transport = await RabbitMqTransport.ConnectAsync(options, stoppingToken);
                await transport.DeclareQueueAsync(queue, stoppingToken);
                await transport.ConsumeAsync<LessonRecorded>(queue,
                    (message, cancellationToken) => HandleAsync(transport, message, cancellationToken), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException { IsTransient: true } or IOException or SocketException
                or PublishException or OperationInterruptedException or TimeoutException or OperationCanceledException)
            {
                logger.LogWarning("Подписка на {Queue} прервана. Повтор подключения через {Seconds} с. Ошибка {ErrorType}.",
                    queue, ReconnectDelay.TotalSeconds, ex.GetType().Name);
                await Task.Delay(ReconnectDelay, stoppingToken);
            }
        }
    }

    internal async Task HandleAsync(RabbitMqTransport transport, LessonRecorded message, CancellationToken cancellationToken)
    {
        var delivery = Activity.Current?.Source.Name == RabbitMQActivitySource.SubscriberSourceName
            ? Activity.Current : null;
        bool completed;
        try
        {
            using var save = Activities.StartActivity("Save lesson and check day");
            completed = await repository.SaveLessonAsync(message, cancellationToken);
            save?.SetTag("day.completed", completed);
            save?.AddEvent(new ActivityEvent("history.postgresql.committed"));
        }
        catch (InvalidDataException ex)
        {
            delivery?.SetStatus(ActivityStatusCode.Error);
            logger.LogWarning("Отклонено сообщение {MessageId}. {Reason}", message.MessageId, ex.Message);
            throw;
        }

        delivery?.SetTag("day.completed", completed);
        if (completed)
        {
            var completion = new DayCompleted(message.SemesterId, message.Day);
            var completionQueue = RabbitMqTransport.DayCompletedQueue(message.SemesterId);
            try
            {
                await transport.PublishAsync(completionQueue, completion, cancellationToken);
            }
            catch (PublishReturnException)
            {
                logger.LogWarning("Событие {MessageId} не маршрутизировано в {Queue}. Доставка занятия будет повторена.",
                    completion.MessageId, completionQueue);
                throw;
            }
        }
    }
}
