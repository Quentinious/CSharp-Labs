using System.Net.Sockets;
using Lab5.Contracts;
using Lab6.Messaging;
using RabbitMQ.Client.Exceptions;

namespace Lab5.Teacher;

internal sealed class LessonPublisher(RabbitMqOptions options, string queue, ILogger<LessonPublisher> logger)
    : IHostedService, IAsyncDisposable
{
    private RabbitMqTransport? _transport;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var transport = await RabbitMqTransport.ConnectAsync(options, cancellationToken);
        try
        {
            await transport.DeclareQueueAsync(queue, cancellationToken);
            Volatile.Write(ref _transport, transport);
        }
        catch
        {
            await transport.DisposeAsync();
            throw;
        }
    }

    public async Task<bool> TryPublishAsync(LessonRecorded message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transport = Volatile.Read(ref _transport);
        if (transport is null)
        {
            return false;
        }

        try
        {
            await transport.PublishAsync(queue, message, cancellationToken);
            return true;
        }
        catch (Exception ex) when (
            ex is PublishException or OperationInterruptedException or IOException or SocketException or TimeoutException
                or OperationCanceledException ||
            ex is ObjectDisposedException && Volatile.Read(ref _transport) is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("Публикация {MessageId} в очередь {Queue} не подтверждена. Ошибка {ErrorType}.",
                message.MessageId, queue, ex.GetType().Name);
            return false;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => DisposeAsync().AsTask();

    public ValueTask DisposeAsync()
    {
        var transport = Interlocked.Exchange(ref _transport, null);
        return transport is null ? ValueTask.CompletedTask : transport.DisposeAsync();
    }
}
