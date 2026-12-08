using Csharp.Persistence;
using Npgsql;

namespace Csharp.Tests;

[Trait("Category", "Integration")]
public class SemesterPersistenceTests : IClassFixture<PostgresTestDatabase>
{
    private readonly PostgresTestDatabase _database;

    public SemesterPersistenceTests(PostgresTestDatabase database)
    {
        _database = database;
    }

    [PostgresFact]
    public async Task SaveAndLoad_RestoresState()
    {
        var session = new SemesterSession(KnownState());
        await _database.Repository.CreateAsync(session.CaptureState());
        await RunAndSave(session, 14);

        var expected = session.CaptureState();
        var loaded = await _database.Repository.LoadAsync(expected.Id);

        Assert.NotNull(loaded);
        AssertStatesEqual(expected, loaded);
    }

    [PostgresTheory]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(14)]
    public async Task Resume_MatchesContinuousRun(int savedDays)
    {
        var initial = KnownState();
        var continuous = new SemesterSession(initial);
        var expectedResults = new List<DaySimulationResult>();
        for (var day = 0; day < 40; day++)
        {
            expectedResults.Add(continuous.SimulateDay());
        }

        var firstPart = new SemesterSession(initial);
        await _database.Repository.CreateAsync(initial);
        await RunAndSave(firstPart, savedDays);

        // A new repository and session have no in-memory state from the first run.
        var restartedRepository = new SemesterRepository(_database.ConnectionString);
        var loaded = await restartedRepository.LoadAsync(initial.Id);
        Assert.NotNull(loaded);
        Assert.Equal(savedDays, loaded.NextDay);

        var resumed = new SemesterSession(loaded);
        for (var day = savedDays; day < 40; day++)
        {
            var result = resumed.SimulateDay();
            Assert.Equal(expectedResults[day], result);

            var state = resumed.CaptureState();
            await restartedRepository.SaveDayAsync(initial.Id, state.Days[^1], state.RandomState);
        }

        var actual = await _database.Repository.LoadAsync(initial.Id);
        Assert.NotNull(actual);
        AssertStatesEqual(continuous.CaptureState(), actual);
    }

    [PostgresFact]
    public async Task SaveFailure_RollsBack()
    {
        var state = KnownState();
        await _database.Repository.CreateAsync(state);

        var lessons = new DayResult(0);
        for (var subject = 0; subject < 5; subject++)
        {
            lessons.Add((Subject)subject, new LessonResult(true, false));
        }
        lessons.Add((Subject)99, new LessonResult(true, false));

        await Assert.ThrowsAsync<PostgresException>(() =>
            _database.Repository.SaveDayAsync(state.Id, new SavedDay(lessons, 1, false), 9876));

        var loaded = await _database.Repository.LoadAsync(state.Id);
        Assert.NotNull(loaded);
        AssertStatesEqual(state, loaded);

        await RunAndSave(new SemesterSession(loaded), 1);
        var retried = await _database.Repository.LoadAsync(state.Id);
        Assert.NotNull(retried);
        Assert.Equal(1, retried.NextDay);
        Assert.Equal(6, retried.Days[0].Lessons.LessonCount);
    }

    [PostgresTheory]
    [InlineData(long.MinValue)]
    [InlineData(long.MaxValue)]
    public async Task CreateAndLoad_RestoresInitialState(long randomState)
    {
        var state = new SemesterState
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            Teachers = KnownState().Teachers.Reverse().ToArray(),
            RandomState = randomState,
            ObservationDays = 7,
            RiskThreshold = 0.125
        };

        await _database.Repository.CreateAsync(state);
        var loaded = await _database.Repository.LoadAsync(state.Id);

        Assert.NotNull(loaded);
        AssertStatesEqual(state, loaded);
    }

    [PostgresFact]
    public async Task InitializeAgain_PreservesSavedState()
    {
        var session = new SemesterSession(KnownState());
        await _database.Repository.CreateAsync(session.CaptureState());
        await RunAndSave(session, 1);

        await _database.Repository.InitializeAsync();
        var expected = session.CaptureState();
        var loaded = await _database.Repository.LoadAsync(expected.Id);

        Assert.NotNull(loaded);
        AssertStatesEqual(expected, loaded);
    }

    [PostgresFact]
    public async Task MissingSemester_LoadReturnsNullAndSaveThrows()
    {
        var id = Guid.NewGuid();
        Assert.Null(await _database.Repository.LoadAsync(id));

        var session = new SemesterSession(KnownState());
        session.SimulateDay();
        var state = session.CaptureState();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _database.Repository.SaveDayAsync(id, state.Days[^1], state.RandomState));

        Assert.Null(await _database.Repository.LoadAsync(id));
        Assert.DoesNotContain(id, await _database.Repository.ListActiveAsync());
    }

    [PostgresFact]
    public async Task CreateFailure_RollsBackSemesterAndTeachers()
    {
        var state = KnownState();
        // Six distinct subjects pass the repository check, but 99 violates the database CHECK.
        state.Teachers[^1] = new Teacher((Subject)99, TeacherRule.DependA,
            Subject.Calculus, Subject.Physics);

        await Assert.ThrowsAsync<PostgresException>(() => _database.Repository.CreateAsync(state));

        Assert.Null(await _database.Repository.LoadAsync(state.Id));
        Assert.DoesNotContain(state.Id, await _database.Repository.ListActiveAsync());

        // Reusing the same UUID also verifies that no partially created rows remain.
        state.Teachers[^1] = KnownState().Teachers[^1];
        await _database.Repository.CreateAsync(state);
        var loaded = await _database.Repository.LoadAsync(state.Id);
        Assert.NotNull(loaded);
        AssertStatesEqual(state, loaded);
    }

    [PostgresTheory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(7)]
    public async Task SaveIncompleteOrOversizedDay_ThrowsWithoutChanges(int lessonCount)
    {
        var state = KnownState();
        await _database.Repository.CreateAsync(state);
        var lessons = new DayResult(0);
        for (var subject = 0; subject < lessonCount; subject++)
        {
            lessons.Add((Subject)subject, new LessonResult(true, false));
        }

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _database.Repository.SaveDayAsync(state.Id, new SavedDay(lessons, 1, false), 9876));

        var loaded = await _database.Repository.LoadAsync(state.Id);
        Assert.NotNull(loaded);
        AssertStatesEqual(state, loaded);
    }

    [PostgresFact]
    public async Task SaveDuplicateDay_ThrowsWithoutChanges()
    {
        var session = new SemesterSession(KnownState());
        await _database.Repository.CreateAsync(session.CaptureState());
        await RunAndSave(session, 1);
        var expected = session.CaptureState();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _database.Repository.SaveDayAsync(expected.Id, expected.Days[0], 9876));

        var loaded = await _database.Repository.LoadAsync(expected.Id);
        Assert.NotNull(loaded);
        AssertStatesEqual(expected, loaded);
    }

    [PostgresFact]
    public async Task ConcurrentSave_OnlyOneWriterCommits()
    {
        var session = new SemesterSession(KnownState());
        await _database.Repository.CreateAsync(session.CaptureState());
        session.SimulateDay();
        var expected = session.CaptureState();
        var anotherRepository = new SemesterRepository(_database.ConnectionString);

        var errors = await Task.WhenAll(
            Record.ExceptionAsync(() => _database.Repository.SaveDayAsync(
                expected.Id, expected.Days[0], expected.RandomState)),
            Record.ExceptionAsync(() => anotherRepository.SaveDayAsync(
                expected.Id, expected.Days[0], expected.RandomState)));

        Assert.Single(errors, error => error is null);
        Assert.IsType<InvalidOperationException>(Assert.Single(errors, error => error is not null));
        var loaded = await _database.Repository.LoadAsync(expected.Id);
        Assert.NotNull(loaded);
        AssertStatesEqual(expected, loaded);
    }

    [PostgresFact]
    public async Task SaveCancelledWhileRowLocked_LeavesStateUnchanged()
    {
        var initial = KnownState();
        await _database.Repository.CreateAsync(initial);
        var session = new SemesterSession(initial);
        session.SimulateDay();
        var state = session.CaptureState();

        await using (var connection = new NpgsqlConnection(_database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(
                "SELECT id FROM semesters WHERE id = $1 FOR UPDATE", connection, transaction);
            command.Parameters.AddWithValue(initial.Id);
            await command.ExecuteScalarAsync();

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _database.Repository.SaveDayAsync(state.Id, state.Days[0], state.RandomState, cancellation.Token));
        }

        var loaded = await _database.Repository.LoadAsync(initial.Id);
        Assert.NotNull(loaded);
        AssertStatesEqual(initial, loaded);
    }

    [PostgresTheory]
    [InlineData("DELETE FROM semester_teachers WHERE semester_id = $1 AND subject = 0", 0)]
    [InlineData("DELETE FROM simulation_days WHERE semester_id = $1 AND day = 0", 2)]
    [InlineData("DELETE FROM lesson_results WHERE semester_id = $1 AND day = 0 AND subject = 0", 1)]
    public async Task LoadInvalidHistory_Throws(string sql, int savedDays)
    {
        var session = new SemesterSession(KnownState());
        var initial = session.CaptureState();
        await _database.Repository.CreateAsync(initial);
        await RunAndSave(session, savedDays);

        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(initial.Id);
        await command.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => _database.Repository.LoadAsync(initial.Id));
    }

    [PostgresFact]
    public async Task ListActive_OrdersIdsAndExcludesClosedSemesters()
    {
        var earlier = new SemesterState
        {
            Id = Guid.NewGuid(),
            CreatedAt = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Teachers = KnownState().Teachers,
            RandomState = 1
        };
        var later = new SemesterState
        {
            Id = Guid.NewGuid(),
            CreatedAt = earlier.CreatedAt.AddDays(1),
            Teachers = KnownState().Teachers,
            RandomState = 2
        };
        var expelled = KnownState();
        var completed = new SemesterState
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            RandomState = 3,
            Teachers = KnownState().Teachers.Select(t =>
                new Teacher(t.Subject, TeacherRule.DependA, t.Subject, Subject.Physics)).ToArray()
        };
        foreach (var state in new[] { later, earlier, expelled, completed })
        {
            await _database.Repository.CreateAsync(state);
        }

        var partialDay = new DayResult(0);
        partialDay.Add(Subject.Calculus, new LessonResult(false, true));
        await _database.Repository.SaveDayAsync(expelled.Id, new SavedDay(partialDay, 0, true), long.MinValue);
        var session = new SemesterSession(completed);
        await RunAndSave(session, SemesterSimulator.SemesterDays);

        var ids = await _database.Repository.ListActiveAsync();
        Assert.Equal(new[] { earlier.Id, later.Id }, ids.Where(id => id == earlier.Id || id == later.Id));
        Assert.DoesNotContain(expelled.Id, ids);
        Assert.DoesNotContain(completed.Id, ids);

        var loadedExpelled = await _database.Repository.LoadAsync(expelled.Id);
        Assert.NotNull(loadedExpelled);
        Assert.False(loadedExpelled.CanResume);
        Assert.Equal("expelled", loadedExpelled.Status);
        Assert.Equal(long.MinValue, loadedExpelled.RandomState);
        Assert.Equal(1, loadedExpelled.Days[0].Lessons.LessonCount);
        Assert.False(loadedExpelled.Days[0].Lessons.GetLesson(Subject.Calculus).Attended);
        Assert.True(loadedExpelled.Days[0].Lessons.GetLesson(Subject.Calculus).WasActuallyAsked);

        var loadedCompleted = await _database.Repository.LoadAsync(completed.Id);
        Assert.NotNull(loadedCompleted);
        Assert.False(loadedCompleted.CanResume);
        Assert.Equal("completed", loadedCompleted.Status);
        AssertStatesEqual(session.CaptureState(), loadedCompleted);

        foreach (var closed in new[] { loadedExpelled, loadedCompleted })
        {
            Assert.Throws<InvalidOperationException>(() => new SemesterSession(closed).SimulateDay());
            await Assert.ThrowsAsync<InvalidOperationException>(() => _database.Repository.SaveDayAsync(
                closed.Id, new SavedDay(new DayResult(closed.NextDay), 0, false), 9876));
        }
    }

    private async Task RunAndSave(SemesterSession session, int count)
    {
        var service = new PersistentSimulationService(_database.Repository, session);
        for (var day = 0; day < count && service.CanResume; day++)
        {
            await service.SimulateAndSaveDayAsync(CancellationToken.None);
        }
    }

    private static SemesterState KnownState()
    {
        var teachers = new Teacher[6];
        foreach (var subject in Enum.GetValues<Subject>())
        {
            teachers[(int)subject] =
                new Teacher(subject, TeacherRule.DependA, subject, Subject.Physics);
        }

        teachers[0] = new Teacher(Subject.Calculus, TeacherRule.Check50,
            Subject.English, Subject.Physics);
        teachers[1] = new Teacher(Subject.LinearAlgebra, TeacherRule.Check50,
            Subject.DiscreteMath, Subject.English);
        teachers[2] = new Teacher(Subject.DiscreteMath, TeacherRule.DependA,
            Subject.Calculus, Subject.English);
        teachers[3] = new Teacher(Subject.Programming, TeacherRule.XorAandB,
            Subject.Calculus, Subject.LinearAlgebra);

        return new SemesterState
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTime.UtcNow,
            Teachers = teachers,
            RandomState = 4815162342,
            ObservationDays = 10,
            RiskThreshold = 0.001
        };
    }

    private static void AssertStatesEqual(SemesterState expected, SemesterState actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.CreatedAt.Ticks / 10, actual.CreatedAt.Ticks / 10);
        Assert.Equal(expected.NextDay, actual.NextDay);
        Assert.Equal(expected.TotalPleasure, actual.TotalPleasure);
        Assert.Equal(expected.Expelled, actual.Expelled);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.RandomState, actual.RandomState);
        Assert.Equal(expected.ObservationDays, actual.ObservationDays);
        Assert.Equal(expected.RiskThreshold, actual.RiskThreshold);

        Assert.Equal(expected.Teachers.Length, actual.Teachers.Length);
        for (var i = 0; i < expected.Teachers.Length; i++)
        {
            Assert.Equal(expected.Teachers[i].Subject, actual.Teachers[i].Subject);
            Assert.Equal(expected.Teachers[i].Rule, actual.Teachers[i].Rule);
            Assert.Equal(expected.Teachers[i].DependA, actual.Teachers[i].DependA);
            Assert.Equal(expected.Teachers[i].DependB, actual.Teachers[i].DependB);
        }

        Assert.Equal(expected.Days.Count, actual.Days.Count);
        for (var day = 0; day < expected.Days.Count; day++)
        {
            var a = expected.Days[day];
            var b = actual.Days[day];
            Assert.Equal(a.TotalPleasure, b.TotalPleasure);
            Assert.Equal(a.Expelled, b.Expelled);
            Assert.Equal(a.Lessons.Day, b.Lessons.Day);
            Assert.Equal(a.Lessons.LessonCount, b.Lessons.LessonCount);
            foreach (var (subject, lesson) in a.Lessons.Lessons)
            {
                var restored = b.Lessons.GetLesson(subject);
                Assert.Equal(lesson.Attended, restored.Attended);
                Assert.Equal(lesson.WasActuallyAsked, restored.WasActuallyAsked);
            }
        }
    }
}
