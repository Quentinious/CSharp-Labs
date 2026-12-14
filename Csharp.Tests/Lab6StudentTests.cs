using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Dapper;
using Lab5.Contracts;
using Lab5.Student;
using Lab6.Messaging;
using Microsoft.AspNetCore.Builder;
using RabbitMQ.Client;
using Csharp.Tests.TestDoubles;
using static Csharp.Tests.Lab6HistorySamples;
using HistoryHost = Lab5.History.Program;
using TeacherHost = Lab5.Teacher.Program;

namespace Csharp.Tests;

public sealed partial class Lab6StudentTests : IAsyncLifetime
{
    private readonly string _lessonQueue = $"lab6.test.student.{Guid.NewGuid():N}";
    private readonly Lab6HistoryTestDatabase _database = new();
    private readonly Lab6TestSchema _teacherStorage = new("teacher");
    private readonly HashSet<string> _completionQueues = [];
    private readonly List<WebApplication> _teachers = [];
    private readonly Dictionary<Subject, Uri> _teacherUrls = [];
    private readonly CancellationTokenSource _deadline = new(
        Debugger.IsAttached ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(90));
    private RabbitMqOptions _options = null!;
    private RabbitMqTransport _transport = null!;
    private IConnection? _probeConnection;
    private IChannel? _probe;
    private WebApplication? _history;
    private Uri _historyUrl = new("http://127.0.0.1:0");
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
        await _transport.DeclareQueueAsync(_lessonQueue, Token);
        await StartHistoryAsync();
    }

    [Lab6HistoryFact]
    public async Task HistoryOutageMakesStudentWaitAndRestartAllowsNextDay()
    {
        await StartTeachersAsync();
        var id = Guid.NewGuid();
        using var barrier = new WaitObservation(id);
        await using var completion = await StartCompletionAsync(id);
        using var wire = new StudentWire();
        using var client = new HttpClient(wire);
        var student = CreateStudent(id, completion, client, AttendAll());
        await StopHistoryAsync();

        var simulation = RunDaysAsync(student, 2, Token);
        await barrier.Reached.Task.WaitAsync(Token);
        Assert.Equal(Enumerable.Repeat(0, Subjects.Length), wire.PostDays);
        Assert.Equal(6u, (await _probe!.QueueDeclarePassiveAsync(_lessonQueue, Token)).MessageCount);
        Assert.Equal(0, await _database.CountLessonsAsync(id, 0, Token));
        Assert.False(simulation.IsCompleted);

        await StartHistoryAsync();
        var result = await simulation.WaitAsync(Token);
        Assert.Equal(new DaySimulationResult(1, 2, 1, false), result);
        Assert.Equal(Enumerable.Repeat(0, Subjects.Length).Concat(Enumerable.Repeat(1, Subjects.Length)), wire.PostDays);
        Assert.Equal(0, wire.PutCount);
        Assert.NotNull(await _database.Repository.GetDayAsync(id, 0, Token));
        Assert.NotNull(await _database.Repository.GetDayAsync(id, 1, Token));
    }

    [Lab6HistoryFact]
    public async Task EarlyAndRepeatedCompletionSurvivesDelayedHttpReplyWithTwoSemesters()
    {
        await StartTeachersAsync();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        await using var firstCompletion = await StartCompletionAsync(firstId);
        await using var secondCompletion = await StartCompletionAsync(secondId);
        using var firstWire = new StudentWire(holdAtPost: Subjects.Length);
        using var secondWire = new StudentWire();
        using var firstClient = new HttpClient(firstWire);
        using var secondClient = new HttpClient(secondWire);
        var first = CreateStudent(firstId, firstCompletion, firstClient, AttendAll());
        var second = CreateStudent(secondId, secondCompletion, secondClient, AttendAll());

        var firstRun = RunDaysAsync(first, 2, Token);
        var secondRun = RunDaysAsync(second, 2, Token);
        try
        {
            await firstWire.ResponseHeld.Task.WaitAsync(Token);
            await firstCompletion.WaitForDayCompletedAsync(0, Token);
            Assert.False(firstRun.IsCompleted);
            Assert.NotNull(await _database.Repository.GetDayAsync(firstId, 0, Token));
            Assert.Equal(0, await _database.CountLessonsAsync(firstId, 1, Token));
            Assert.Equal(2, (await secondRun.WaitAsync(Token)).TotalPleasure);

            await _transport.PublishAsync(RabbitMqTransport.DayCompletedQueue(firstId), new DayCompleted(firstId, 0), Token);
        }
        finally
        {
            firstWire.ReleaseResponse.TrySetResult();
        }

        Assert.Equal(2, (await firstRun.WaitAsync(Token)).TotalPleasure);
        Assert.Equal(6, await _database.CountLessonsAsync(firstId, 1, Token));
        Assert.Equal(6, await _database.CountLessonsAsync(secondId, 1, Token));
        Assert.Equal(0, firstWire.PutCount + secondWire.PutCount);
    }

    [Lab6HistoryFact]
    public async Task ExpulsionWaitsForStoredPrefixAndNeverStartsAnotherDay()
    {
        await StartTeachersAsync(Subject.DiscreteMath);
        var id = Guid.NewGuid();
        using var barrier = new WaitObservation(id);
        await using var completion = await StartCompletionAsync(id);
        using var wire = new StudentWire();
        using var client = new HttpClient(wire);
        var strategy = new StubSkipStrategy(Subjects.Select(subject => subject != Subject.DiscreteMath).ToArray());
        var student = CreateStudent(id, completion, client, strategy);
        await StopHistoryAsync();
        var simulation = RunDaysAsync(student, 10, Token);

        await barrier.Reached.Task.WaitAsync(Token);
        Assert.Equal(new[] { 0, 0, 0 }, wire.PostDays);
        Assert.False(simulation.IsCompleted);
        Assert.Equal(3u, (await _probe!.QueueDeclarePassiveAsync(_lessonQueue, Token)).MessageCount);

        await StartHistoryAsync();
        Assert.Equal(new DaySimulationResult(0, 0, 0, true), await simulation.WaitAsync(Token));
        Assert.Equal(new[] { 0 }, strategy.CalledDays);
        var stored = (await _database.Repository.GetDayAsync(id, 0, Token))!;
        Assert.Equal(Subjects.Take(3), stored.Lessons.Select(lesson => lesson.Subject));
        Assert.True(stored.Lessons[^1].CausesExpulsion);
        Assert.Equal(0, wire.PutCount);
    }

    [Lab6HistoryFact]
    public async Task CancellationAtBarrierDoesNotAdvanceAndLeavesDurableQueue()
    {
        await StartTeachersAsync();
        var id = Guid.NewGuid();
        using var barrier = new WaitObservation(id);
        await using var completion = await StartCompletionAsync(id);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var wire = new StudentWire();
        using var client = new HttpClient(wire);
        var student = CreateStudent(id, completion, client, AttendAll());
        await StopHistoryAsync();
        var simulation = RunDaysAsync(student, 2, cancel.Token);

        await barrier.Reached.Task.WaitAsync(Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => simulation);
        Assert.Equal(Enumerable.Repeat(0, Subjects.Length), wire.PostDays);
        Assert.Equal(0, await _database.CountLessonsAsync(id, 0, Token));
        await completion.DisposeAsync();

        var queue = await _probe!.QueueDeclarePassiveAsync(RabbitMqTransport.DayCompletedQueue(id), Token);
        Assert.Equal(0u, queue.ConsumerCount);
        Assert.Equal(0, wire.PutCount);
    }

    [Lab6HistoryFact]
    public async Task DeterministicHundredDaysConfirmEveryResultBeforeFinishing()
    {
        await StartTeachersAsync();
        var id = Guid.NewGuid();
        await using var completion = await StartCompletionAsync(id);
        using var wire = new StudentWire();
        using var client = new HttpClient(wire);
        var student = CreateStudent(id, completion, client, AttendAll());

        var result = await RunDaysAsync(student, SemesterRoutes.SemesterDays, Token);
        Assert.Equal(new DaySimulationResult(99, 100, 1, false), result);
        Assert.Equal(600, wire.PostDays.Length);
        Assert.Equal(0, wire.PutCount);
        Assert.Equal(6, (await _database.Repository.GetDayAsync(id, 99, Token))!.Lessons.Length);
        await Assert.ThrowsAsync<InvalidOperationException>(() => student.SimulateDayAsync(Token));

        await using var connection = await _database.DataSource.OpenConnectionAsync(Token);
        var total = await connection.QuerySingleAsync<int>(new CommandDefinition("""
            SELECT count(*) FROM history_days WHERE semester_id = @Id AND completed AND NOT expelled
            """, new { Id = id }, cancellationToken: Token));
        Assert.Equal(100, total);
    }

    private async Task StartHistoryAsync()
    {
        var app = HistoryHost.Build(
            [.. ServiceArguments(_historyUrl.ToString()), "--ConnectionStrings:Lab6History", _database.ConnectionString],
            _database.Schema);
        _history = app;
        await app.StartAsync(Token);
        _historyUrl = new Uri(app.Urls.Single());
    }

    private async Task StopHistoryAsync()
    {
        if (_history is { } history)
        {
            _history = null;
            await using var owned = history;
            await history.StopAsync();
        }
    }

    private async Task StartTeachersAsync(Subject? alwaysAsk = null, bool predictableSkips = false)
    {
        foreach (var subject in Subjects)
        {
            bool randomRule = subject == Subject.Calculus || subject == alwaysAsk;
            var teacher = new Teacher(subject, randomRule ? TeacherRule.Check50 : TeacherRule.DependA,
                predictableSkips ? Subject.English : Subject.Calculus, Subject.Physics);
            var random = new SequenceRandomSource(Enumerable.Repeat(0, 2 * SemesterRoutes.SemesterDays).ToArray());
            _teachers.Add(TeacherHost.Build(
                [.. ServiceArguments("http://127.0.0.1:0"), "--HistoryUrl", _historyUrl.ToString(),
                    "--ConnectionStrings:Lab6Teacher", _teacherStorage.ConnectionString], teacher, random,
                _teacherStorage.Name));
        }

        await Task.WhenAll(_teachers.Select(teacher => teacher.StartAsync(Token)));
        for (int i = 0; i < Subjects.Length; i++)
        {
            _teacherUrls.Add(Subjects[i], new Uri(_teachers[i].Urls.Single()));
        }
    }

    private string[] ServiceArguments(string address) =>
    [
        "--LabMode", "Queues", "--urls", address, "--Logging:LogLevel:Default", "Critical",
        "--RabbitMq:HostName", _options.HostName, "--RabbitMq:Port", _options.Port.ToString(CultureInfo.InvariantCulture),
        "--RabbitMq:VirtualHost", _options.VirtualHost, "--RabbitMq:LessonResultsQueue", _lessonQueue
    ];

    private Task<DayCompletionConsumer> StartCompletionAsync(Guid id, int firstDay = 0)
    {
        _completionQueues.Add(RabbitMqTransport.DayCompletedQueue(id));
        return DayCompletionConsumer.StartAsync(id, _options, Token, firstDay);
    }

    private HttpStudent CreateStudent(Guid id, DayCompletionConsumer completion, HttpClient client, ISkipStrategy strategy) =>
        new(id, strategy, client, _historyUrl, _teacherUrls, completion);

    private static StubSkipStrategy AttendAll() => new(Subjects.Select(_ => true).ToArray());

    private static async Task<DaySimulationResult> RunDaysAsync(HttpStudent student, int days, CancellationToken token)
    {
        var result = await student.SimulateDayAsync(token);
        for (int day = 1; day < days && !result.Expelled; day++)
        {
            result = await student.SimulateDayAsync(token);
        }
        return result;
    }

    public async Task DisposeAsync()
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await Task.WhenAll(_teachers.Select(async app =>
            {
                await using var teacher = app;
                await teacher.StopAsync(cleanup.Token);
            }).Append(StopHistoryAsync()));
            if (_transport is not null)
            {
                await _transport.DisposeAsync();
            }
            if (_probe is not null)
            {
                await using var channel = _probe;
                foreach (var queue in _completionQueues.Prepend(_lessonQueue))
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
                await _teacherStorage.DisposeAsync();
                if (_studentStorage is not null)
                {
                    await _studentStorage.DisposeAsync();
                }
            }
        }
    }

    private sealed class WaitObservation : IDisposable
    {
        private readonly ActivityListener _listener;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WaitObservation(Guid id)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == DayCompletionConsumer.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = activity =>
                {
                    if ((string?)activity.GetTagItem("semester.id") == id.ToString("D") &&
                        Equals(activity.GetTagItem("semester.day"), 0))
                    {
                        Reached.TrySetResult();
                    }
                }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class StudentWire(int holdAtPost = 0) : DelegatingHandler(new HttpClientHandler())
    {
        private readonly ConcurrentQueue<int> _postDays = new();
        private int _putCount;
        public int[] PostDays => _postDays.ToArray();
        public int PutCount => Volatile.Read(ref _putCount);
        public TaskCompletionSource ResponseHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Put)
            {
                Interlocked.Increment(ref _putCount);
            }
            if (request.Method == HttpMethod.Post)
            {
                var day = int.Parse(request.RequestUri!.Segments[4].TrimEnd('/'), CultureInfo.InvariantCulture);
                _postDays.Enqueue(day);
            }

            var response = await base.SendAsync(request, token);
            if (request.Method == HttpMethod.Post && holdAtPost == _postDays.Count && ResponseHeld.TrySetResult())
            {
                try
                {
                    await ReleaseResponse.Task.WaitAsync(token);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }
            return response;
        }
    }
}
