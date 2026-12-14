using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Lab5.Contracts;
using Lab5.History;
using Lab6.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using static Csharp.Tests.Lab6HistorySamples;
using HistoryHost = Lab5.History.Program;

namespace Csharp.Tests;

public sealed class Lab6HistoryTests : IAsyncLifetime
{
    private readonly string _lessonsQueue = $"lab6.test.history.{Guid.NewGuid():N}";
    private readonly List<string> _completionQueues = new();
    private readonly Lab6HistoryTestDatabase _database = new();
    private readonly CancellationTokenSource _deadline = new(
        Debugger.IsAttached ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(40));
    private RabbitMqOptions _options = null!;
    private RabbitMqTransport _transport = null!;
    private IConnection? _probeConnection;
    private IChannel? _probe;
    private IChannel Probe => _probe!;
    private CancellationToken Token => _deadline.Token;

    public async Task InitializeAsync()
    {
        await _database.Repository.InitializeAsync(Token);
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
        _probeConnection = await factory.CreateConnectionAsync(Token);
        _probe = await _probeConnection.CreateChannelAsync(cancellationToken: Token);
        _transport = await RabbitMqTransport.ConnectAsync(_options, Token);
        await _transport.DeclareQueueAsync(_lessonsQueue, Token);
    }

    [Lab6HistoryFact]
    public async Task Worker_ProcessesBacklogAndServesCompletedDaysAcrossRestartForSeparateSemesters()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var firstCompletionQueue = await DeclareCompletionAsync(first);
        var secondCompletionQueue = await DeclareCompletionAsync(second);

        await PublishAsync(Lesson(second, Subject.DiscreteMath, expelled: true));
        foreach (var subject in Subjects.Take(5).Reverse())
        {
            await PublishAsync(Lesson(first, subject));
        }
        Assert.Equal(6u, (await Probe.QueueDeclarePassiveAsync(_lessonsQueue, Token)).MessageCount);

        await using (var history = BuildHistory())
        {
            await history.StartAsync(Token);
            using var client = new HttpClient { BaseAddress = new Uri(history.Urls.Single()) };
            await WaitForLessonCountAsync(first, 0, 5);
            await WaitForLessonCountAsync(second, 0, 1);

            using var partial = await client.GetAsync(SemesterRoutes.Day(first, 0), Token);
            Assert.Equal(HttpStatusCode.NotFound, partial.StatusCode);
            using var partialPrevious = await client.GetAsync(SemesterRoutes.Previous(first, 1, Subject.Physics), Token);
            Assert.Equal(HttpStatusCode.NotFound, partialPrevious.StatusCode);
            using var put = await client.PutAsJsonAsync(SemesterRoutes.Day(first, 0),
                new DayOutcomes(Subjects.Select(subject => Outcome(subject)).ToArray()), Token);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, put.StatusCode);
            Assert.Null(await Probe.BasicGetAsync(firstCompletionQueue, autoAck: true, cancellationToken: Token));
            Assert.Null(await Probe.BasicGetAsync(secondCompletionQueue, autoAck: true, cancellationToken: Token));

            await PublishAsync(Lesson(second, Subject.Calculus));
            await PublishAsync(Lesson(first, Subject.English));
            await PublishAsync(Lesson(second, Subject.LinearAlgebra));
            Assert.Equal(new DayCompleted(first, 0), await ReadCompletionAsync(firstCompletionQueue));
            Assert.Equal(new DayCompleted(second, 0), await ReadCompletionAsync(secondCompletionQueue));

            var normal = await client.GetFromJsonAsync<DayOutcomes>(SemesterRoutes.Day(first, 0), Token);
            var expelled = await client.GetFromJsonAsync<DayOutcomes>(SemesterRoutes.Day(second, 0), Token);
            Assert.Equal(Subjects, normal!.Lessons.Select(lesson => lesson.Subject));
            Assert.Equal(Subjects.Take(3), expelled!.Lessons.Select(lesson => lesson.Subject));
            Assert.True(expelled.Lessons[^1].CausesExpulsion);
            Assert.Equal(Outcome(Subject.English), await client.GetFromJsonAsync<LessonOutcome>(
                SemesterRoutes.Previous(first, 1, Subject.English), Token));

            await history.StopAsync(Token);
        }

        await PublishAsync(Lesson(first, Subject.Calculus, expelled: true, day: 1));
        Assert.Equal(1u, (await Probe.QueueDeclarePassiveAsync(_lessonsQueue, Token)).MessageCount);
        await using var restarted = BuildHistory();
        await restarted.StartAsync(Token);
        using var afterRestart = new HttpClient { BaseAddress = new Uri(restarted.Urls.Single()) };
        Assert.Equal(new DayCompleted(first, 1), await ReadCompletionAsync(firstCompletionQueue));
        Assert.Equal(Outcome(Subject.English), await afterRestart.GetFromJsonAsync<LessonOutcome>(
            SemesterRoutes.Previous(first, 1, Subject.English), Token));
        var latest = await afterRestart.GetFromJsonAsync<DayOutcomes>(SemesterRoutes.Day(first, 1), Token);
        Assert.True(Assert.Single(latest!.Lessons).CausesExpulsion);
    }

    [Lab6HistoryFact]
    public async Task CompletionAppearsOnlyAfterTheFinishingTransactionCanCommit()
    {
        var id = Guid.NewGuid();
        var completionQueue = await DeclareCompletionAsync(id);
        foreach (var subject in Subjects.Take(5))
        {
            await _database.Repository.SaveLessonAsync(Lesson(id, subject), Token);
        }

        await using var connection = await _database.DataSource.OpenConnectionAsync(Token);
        await using var blocker = await connection.BeginTransactionAsync(Token);
        await connection.QuerySingleAsync<int>(new CommandDefinition("""
            SELECT day FROM history_days WHERE semester_id = @Id AND day = 0 FOR UPDATE
            """, new { Id = id }, blocker, cancellationToken: Token));

        var handler = CreateHandler();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var subscription = _transport.ConsumeAsync<LessonRecorded>(_lessonsQueue, (message, cancellationToken) =>
        {
            arrived.TrySetResult();
            return handler.HandleAsync(_transport, message, cancellationToken);
        }, stop.Token);

        try
        {
            await PublishAsync(Lesson(id, Subject.English));
            await arrived.Task.WaitAsync(Token);
            Assert.Null(await _database.Repository.GetDayAsync(id, 0, Token));
            Assert.Null(await Probe.BasicGetAsync(completionQueue, autoAck: true, cancellationToken: Token));

            await blocker.CommitAsync(Token);
            Assert.Equal(new DayCompleted(id, 0), await ReadCompletionAsync(completionQueue));
            Assert.Equal(6, (await _database.Repository.GetDayAsync(id, 0, Token))!.Lessons.Length);
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => subscription);
        }
    }

    [Lab6HistoryFact]
    public async Task Worker_RetriesMissingRouteAfterCommitAndPublishesOnceRouteExists()
    {
        var id = Guid.NewGuid();
        await using var history = BuildHistory();
        await history.StartAsync(Token);
        await PublishAsync(Lesson(id, Subject.Calculus, expelled: true));

        await WaitForAsync(async () => await _database.Repository.GetDayAsync(id, 0, Token) is not null);
        await WaitForAsync(async () =>
        {
            var queue = await Probe.QueueDeclarePassiveAsync(_lessonsQueue, Token);
            return queue.MessageCount == 1 && queue.ConsumerCount == 0;
        });

        var completionQueue = await DeclareCompletionAsync(id);
        Assert.Equal(new DayCompleted(id, 0), await ReadCompletionAsync(completionQueue));
        Assert.Equal(1, await _database.CountLessonsAsync(id, 0, Token));
        Assert.True(Assert.Single((await _database.Repository.GetDayAsync(id, 0, Token))!.Lessons).CausesExpulsion);
    }

    [Lab6HistoryFact]
    public async Task RetriesBothWindowsAroundCompletionPublicationWithoutChangingHistory()
    {
        var id = Guid.NewGuid();
        var completionQueue = await DeclareCompletionAsync(id);
        var lesson = Lesson(id, Subject.Calculus, expelled: true);
        var handler = CreateHandler();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var beforePublish = new IOException("Тестовый сбой после COMMIT, до публикации.");
        var interrupted = _transport.ConsumeAsync<LessonRecorded>(_lessonsQueue, async (message, cancellationToken) =>
        {
            Assert.True(await _database.Repository.SaveLessonAsync(message, cancellationToken));
            throw beforePublish;
        }, stop.Token);
        await PublishAsync(lesson);
        Assert.Same(beforePublish, await Assert.ThrowsAsync<IOException>(() => interrupted));
        Assert.NotNull(await _database.Repository.GetDayAsync(id, 0, Token));
        Assert.Null(await Probe.BasicGetAsync(completionQueue, autoAck: true, cancellationToken: Token));

        var beforeAck = new IOException("Тестовый сбой после confirm, до ACK.");
        var failed = _transport.ConsumeAsync<LessonRecorded>(_lessonsQueue, async (message, cancellationToken) =>
        {
            await handler.HandleAsync(_transport, message, cancellationToken);
            throw beforeAck;
        }, stop.Token);
        Assert.Same(beforeAck, await Assert.ThrowsAsync<IOException>(() => failed));
        var first = await ReadCompletionAsync(completionQueue);
        Assert.Equal(new DayCompleted(id, 0), first);
        Assert.Equal(1u, (await Probe.QueueDeclarePassiveAsync(_lessonsQueue, Token)).MessageCount);

        var restarted = _transport.ConsumeAsync<LessonRecorded>(_lessonsQueue,
            (message, cancellationToken) => handler.HandleAsync(_transport, message, cancellationToken), stop.Token);
        try
        {
            var second = await ReadCompletionAsync(completionQueue);
            Assert.Equal(first, second);
            Assert.Equal(first.MessageId, second.MessageId);
            Assert.Equal(1, await _database.CountLessonsAsync(id, 0, Token));
            Assert.Equal(lesson.Outcome, Assert.Single((await _database.Repository.GetDayAsync(id, 0, Token))!.Lessons));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restarted);
        }
    }

    [Lab6HistoryFact]
    public async Task Worker_RejectsConflictingAndLateLessonsAndContinuesWithOtherSemesters()
    {
        var expelledId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var expelledQueue = await DeclareCompletionAsync(expelledId);
        var otherQueue = await DeclareCompletionAsync(otherId);
        var expelled = Lesson(expelledId, Subject.Calculus, expelled: true);
        await using var history = BuildHistory();
        await history.StartAsync(Token);

        await PublishAsync(expelled);
        Assert.Equal(new DayCompleted(expelledId, 0), await ReadCompletionAsync(expelledQueue));
        await PublishAsync(expelled with { Outcome = expelled.Outcome with { Attended = true } });
        await PublishAsync(Lesson(expelledId, Subject.LinearAlgebra));
        await PublishAsync(Lesson(otherId, Subject.Calculus, expelled: true));
        Assert.Equal(new DayCompleted(otherId, 0), await ReadCompletionAsync(otherQueue));

        Assert.Null(await Probe.BasicGetAsync(expelledQueue, autoAck: true, cancellationToken: Token));
        Assert.Equal(1, await _database.CountLessonsAsync(expelledId, 0, Token));
        Assert.Equal(expelled.Outcome, Assert.Single((await _database.Repository.GetDayAsync(expelledId, 0, Token))!.Lessons));
    }

    private LessonResultConsumer CreateHandler() => new(
        _database.Repository, _options, _lessonsQueue, NullLogger<LessonResultConsumer>.Instance);

    private WebApplication BuildHistory() => HistoryHost.Build(
    [
        "--LabMode", "Queues", "--urls", "http://127.0.0.1:0", "--Logging:LogLevel:Default", "Critical",
        "--ConnectionStrings:Lab6History", _database.ConnectionString,
        "--RabbitMq:HostName", _options.HostName, "--RabbitMq:Port", _options.Port.ToString(CultureInfo.InvariantCulture),
        "--RabbitMq:VirtualHost", _options.VirtualHost, "--RabbitMq:LessonResultsQueue", _lessonsQueue
    ], _database.Schema);

    private async Task<string> DeclareCompletionAsync(Guid id)
    {
        var queue = RabbitMqTransport.DayCompletedQueue(id);
        _completionQueues.Add(queue);
        await _transport.DeclareQueueAsync(queue, Token);
        return queue;
    }

    private Task PublishAsync(LessonRecorded message) => _transport.PublishAsync(_lessonsQueue, message, Token);

    private async Task<DayCompleted> ReadCompletionAsync(string queue)
    {
        BasicGetResult? delivery = null;
        await WaitForAsync(async () =>
        {
            delivery = await Probe.BasicGetAsync(queue, autoAck: true, cancellationToken: Token);
            return delivery is not null;
        });

        var message = Assert.IsType<DayCompleted>(
            JsonSerializer.Deserialize<DayCompleted>(delivery!.Body.Span, JsonSerializerOptions.Web));
        Assert.Equal(message.MessageId, delivery.BasicProperties.MessageId);
        return message;
    }

    private Task WaitForLessonCountAsync(Guid id, int day, int count) =>
        WaitForAsync(async () => await _database.CountLessonsAsync(id, day, Token) == count);

    private async Task WaitForAsync(Func<Task<bool>> check)
    {
        while (!await check())
        {
            await Task.Delay(30, Token);
        }
    }

    public async Task DisposeAsync()
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            if (_transport is not null)
            {
                await _transport.DisposeAsync();
            }
            if (_probe is not null)
            {
                await using var channel = _probe;
                foreach (var queue in _completionQueues.Prepend(_lessonsQueue))
                {
                    await channel.QueueDeleteAsync(queue, ifUnused: true, cancellationToken: cleanup.Token);
                }
            }
        }
        finally
        {
            _deadline.Dispose();
            try
            {
                if (_probeConnection is not null)
                {
                    await _probeConnection.DisposeAsync();
                }
            }
            finally
            {
                await _database.DisposeAsync();
            }
        }
    }
}
