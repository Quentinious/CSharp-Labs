using System.Text.Json;
using Csharp.Tests.TestDoubles;
using Dapper;
using Lab5.Contracts;
using Lab5.Student;
using Lab6.Messaging;
using static Csharp.Tests.Lab6HistorySamples;

namespace Csharp.Tests;

public sealed class Lab6StudentCheckpointTests
{
    [Lab6PostgresFact]
    public async Task CheckpointBeforeFirstPostSurvivesCloseAndLocksOnlyItsOwnSemester()
    {
        await using var storage = new Lab6TestSchema("student");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var id = Guid.NewGuid();
        bool[] attendance = [true, false, false, true, false, true];
        await using (var session = await OpenAsync(id, resume: false, days: 3))
        {
            await session.SaveAttendanceAsync(0, attendance, deadline.Token);
            await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(id, resume: true));
            await using var another = await OpenAsync(Guid.NewGuid(), resume: false, days: 1);
            Assert.True(another.State.IsActive);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(Guid.NewGuid(), resume: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(id, resume: true, days: 2));
        await using var reopened = await OpenAsync(id, resume: true);
        Assert.Equal(3, reopened.State.TargetDays);
        Assert.Equal(0, reopened.State.NextDay);
        Assert.Equal(attendance, reopened.State.PendingAttendance);

        Task<StudentSemester> OpenAsync(Guid semester, bool resume, int? days = null) =>
            StudentSemester.OpenAsync(storage.ConnectionString, semester, resume, days, deadline.Token, storage.Name);
    }
}

public sealed partial class Lab6StudentTests
{
    private Lab6TestSchema? _studentStorage;

    [Lab6HistoryFact]
    public async Task ResumeAfterPartialDayUsesSameAttendanceAndKeepsOneHistoryResultPerSubject()
    {
        await StartTeachersAsync();
        var id = Guid.NewGuid();
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            await using var checkpoint = await OpenStudentAsync(id, days: 2);
            await using var completion = await StartCompletionAsync(id);
            using var wire = new StudentWire(holdAtPost: 2);
            using var client = new HttpClient(wire);
            var student = TrackedStudent(id, checkpoint, completion, client, AttendAll());
            var pending = student.SimulateDayAsync(cancel.Token);
            await wire.ResponseHeld.Task.WaitAsync(Token);
            Assert.Equal(new[] { 0, 0 }, wire.PostDays);
            Assert.All(checkpoint.State.PendingAttendance!, choice => Assert.True(choice));
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }

        await using var resumed = await OpenStudentAsync(id, resume: true);
        Assert.Equal(0, resumed.State.NextDay);
        await using var resumedCompletion = await StartCompletionAsync(id);
        using var resumedWire = new StudentWire();
        using var resumedClient = new HttpClient(resumedWire);
        var nextStrategy = new StubSkipStrategy(Subjects.Select(_ => false).ToArray());
        var recovered = TrackedStudent(id, resumed, resumedCompletion, resumedClient, nextStrategy);
        await recovered.RestoreHistoryAsync(Token);
        Assert.Equal(new DaySimulationResult(0, 1, 1, false), await recovered.SimulateDayAsync(Token));
        Assert.Empty(nextStrategy.CalledDays);
        Assert.Equal(6, await _database.CountLessonsAsync(id, 0, Token));
        Assert.Equal(6, resumedWire.PostDays.Length);
        Assert.Null(resumed.State.PendingAttendance);
    }

    [Lab6HistoryFact]
    public async Task ResumeAfterAllRepliesBeforeCompletionRestartsDayAndCommitsExpulsionOnlyOnce()
    {
        await StartTeachersAsync(Subject.DiscreteMath);
        await StopHistoryAsync();
        var id = Guid.NewGuid();
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            await using var checkpoint = await OpenStudentAsync(id, days: 3);
            await using var completion = await StartCompletionAsync(id);
            using var observer = new WaitObservation(id);
            using var wire = new StudentWire();
            using var client = new HttpClient(wire);
            var strategy = new StubSkipStrategy(Subjects.Select(subject => subject != Subject.DiscreteMath).ToArray());
            var student = TrackedStudent(id, checkpoint, completion, client, strategy);
            var pending = student.SimulateDayAsync(cancel.Token);
            await observer.Reached.Task.WaitAsync(Token);
            Assert.Equal(new[] { 0, 0, 0 }, wire.PostDays);
            Assert.Equal(0, checkpoint.State.NextDay);
            Assert.Equal(3u, (await _probe!.QueueDeclarePassiveAsync(_lessonQueue, Token)).MessageCount);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }

        await StartHistoryAsync();
        await using (var checkpoint = await OpenStudentAsync(id, resume: true))
        await using (var completion = await StartCompletionAsync(id))
        {
            using var wire = new StudentWire();
            using var client = new HttpClient(wire);
            var student = TrackedStudent(id, checkpoint, completion, client, AttendAll());
            Assert.Equal(new DaySimulationResult(0, 0, 0, true), await student.SimulateDayAsync(Token));
            Assert.Equal(3, await _database.CountLessonsAsync(id, 0, Token));
            Assert.Equal(new[] { 0, 0, 0 }, wire.PostDays);
        }

        await using var finished = await OpenStudentAsync(id, resume: true);
        Assert.False(finished.State.IsActive);
        Assert.True(finished.State.Expelled);
        Assert.Equal(1, finished.State.NextDay);
        Assert.Null(finished.State.PendingAttendance);
    }

    [Lab6HistoryFact]
    public async Task ResumeAfterAcknowledgedEventWithoutCheckpointTriggersNewCompletion()
    {
        await StartTeachersAsync();
        var id = Guid.NewGuid();
        var queue = RabbitMqTransport.DayCompletedQueue(id);
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            await using var checkpoint = await OpenStudentAsync(id, days: 1);
            await using var completion = await StartCompletionAsync(id);
            using var wire = new StudentWire(holdAtPost: Subjects.Length);
            using var client = new HttpClient(wire);
            var student = TrackedStudent(id, checkpoint, completion, client, AttendAll());
            var pending = student.SimulateDayAsync(cancel.Token);
            await wire.ResponseHeld.Task.WaitAsync(Token);
            await completion.WaitForDayCompletedAsync(0, Token);

            // При prefetch=1 доставка следующего сообщения доказывает получение первого ACK брокером.
            await _transport.PublishAsync(queue, new DayCompleted(id, 1), Token);
            while ((await _probe!.QueueDeclarePassiveAsync(queue, Token)).MessageCount != 0)
            {
                await Task.Delay(15, Token);
            }

            Assert.Equal(0, checkpoint.State.NextDay);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            await completion.DisposeAsync();
            var remaining = await _probe.BasicGetAsync(queue, autoAck: true, Token);
            if (remaining is not null)
            {
                var sentinel = JsonSerializer.Deserialize<DayCompleted>(remaining.Body.Span, JsonSerializerOptions.Web);
                Assert.Equal(1, sentinel!.Day);
            }
            Assert.Equal(0u, (await _probe.QueueDeclarePassiveAsync(queue, Token)).MessageCount);
        }

        await using var reopened = await OpenStudentAsync(id, resume: true);
        await using var resumed = await StartCompletionAsync(id);
        using var resumedClient = new HttpClient();
        var recovered = TrackedStudent(id, reopened, resumed, resumedClient, AttendAll());
        Assert.Equal(new DaySimulationResult(0, 1, 1, false), await recovered.SimulateDayAsync(Token));
        Assert.False(reopened.State.IsActive);
        Assert.Equal(6, await _database.CountLessonsAsync(id, 0, Token));
    }

    [Lab6HistoryFact]
    public async Task HundredDaysWithRestoredStrategyMatchContinuousSemester()
    {
        await StartTeachersAsync(predictableSkips: true);
        const int target = SemesterRoutes.SemesterDays;
        const int split = 45;
        var baseline = Guid.NewGuid();
        var id = Guid.NewGuid();
        DaySimulationResult expected;
        using var client = new HttpClient();
        await using (var checkpoint = await OpenStudentAsync(baseline, days: target))
        await using (var completion = await StartCompletionAsync(baseline))
        {
            var continuous = TrackedStudent(baseline, checkpoint, completion, client, new StudentStrategy());
            expected = await RunDaysAsync(continuous, target, Token);
        }

        await using (var checkpoint = await OpenStudentAsync(id, days: target))
        await using (var completion = await StartCompletionAsync(id))
        {
            var first = TrackedStudent(id, checkpoint, completion, client, new StudentStrategy());
            Assert.Equal(split - 1, (await RunDaysAsync(first, split, Token)).Day);
        }

        await using (var checkpoint = await OpenStudentAsync(id, resume: true))
        await using (var completion = await StartCompletionAsync(id, firstDay: split))
        {
            Assert.Equal(split, checkpoint.State.NextDay);
            Assert.Null(checkpoint.State.PendingAttendance);
            await _transport.PublishAsync(RabbitMqTransport.DayCompletedQueue(id), new DayCompleted(id, split - 1), Token);
            var restored = TrackedStudent(id, checkpoint, completion, client, new StudentStrategy());
            await restored.RestoreHistoryAsync(Token);
            Assert.Equal(expected, await RunDaysAsync(restored, target - split, Token));
        }

        await using var finished = await OpenStudentAsync(id, resume: true);
        Assert.Equal(target, finished.State.NextDay);
        Assert.False(finished.State.IsActive);
        Assert.False(finished.State.Expelled);
        Assert.True(finished.State.TotalPleasure > target);
        var continuousRows = await ReadLessonsAsync(baseline);
        Assert.Equal(600, continuousRows.Length);
        Assert.Equal(continuousRows, await ReadLessonsAsync(id));
    }

    private Task<StudentSemester> OpenStudentAsync(Guid id, bool resume = false, int? days = null)
    {
        var storage = _studentStorage ??= new Lab6TestSchema("student");
        return StudentSemester.OpenAsync(storage.ConnectionString, id, resume, days, Token, storage.Name);
    }

    private HttpStudent TrackedStudent(Guid id, StudentSemester checkpoint, DayCompletionConsumer completion,
        HttpClient client, ISkipStrategy strategy) =>
        new(id, strategy, client, _historyUrl, _teacherUrls, completion, checkpoint);

    private async Task<SavedLesson[]> ReadLessonsAsync(Guid id)
    {
        await using var connection = await _database.DataSource.OpenConnectionAsync(Token);
        var rows = await connection.QueryAsync<SavedLesson>(new CommandDefinition("""
            SELECT day AS "Day", subject AS "Subject", attended AS "Attended", asked AS "Asked"
            FROM lesson_results WHERE semester_id = @Id ORDER BY day, subject
            """, new { Id = id }, cancellationToken: Token));
        return rows.ToArray();
    }

    private sealed record SavedLesson(int Day, int Subject, bool Attended, bool Asked);
}
