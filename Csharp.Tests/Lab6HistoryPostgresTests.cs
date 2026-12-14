using Dapper;
using Lab5.Contracts;
using Lab5.History;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static Csharp.Tests.Lab6HistorySamples;

namespace Csharp.Tests;

internal class Lab6PostgresFactAttribute : FactAttribute
{
    public Lab6PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LAB6_TEST_POSTGRES")))
        {
            Skip = "Задайте LAB6_TEST_POSTGRES для интеграционных тестов PostgreSQL ЛР №6.";
        }
    }
}

internal sealed class Lab6HistoryFactAttribute : Lab6PostgresFactAttribute
{
    public Lab6HistoryFactAttribute()
    {
        if (Skip is null && Environment.GetEnvironmentVariable("LAB6_TEST_RABBITMQ") != "1")
        {
            Skip = "Задайте LAB6_TEST_RABBITMQ=1 и учётные данные брокера для интеграционных тестов ЛР №6.";
        }
    }
}

internal static class Lab6HistorySamples
{
    public static Subject[] Subjects { get; } = Enum.GetValues<Subject>();

    public static LessonOutcome Outcome(Subject subject, bool expelled = false) => new(subject, !expelled, expelled);

    public static LessonRecorded Lesson(Guid id, Subject subject, bool expelled = false, int day = 0) =>
        new(id, day, Outcome(subject, expelled));
}

internal sealed class Lab6HistoryTestDatabase : IAsyncDisposable
{
    public string Schema { get; } = $"lab6_history_test_{Guid.NewGuid():N}";
    public string ConnectionString { get; } = Environment.GetEnvironmentVariable("LAB6_TEST_POSTGRES")
        ?? throw new InvalidOperationException("Задайте LAB6_TEST_POSTGRES.");
    public NpgsqlDataSource DataSource { get; }
    public HistoryRepository Repository { get; }

    public Lab6HistoryTestDatabase()
    {
        DataSource = HistoryRepository.CreateDataSource(ConnectionString, Schema);
        Repository = new HistoryRepository(DataSource, Schema, NullLogger<HistoryRepository>.Instance);
    }

    public async Task<int> CountLessonsAsync(Guid id, int day, CancellationToken cancellationToken)
    {
        await using var connection = await DataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleAsync<int>(new CommandDefinition("""
            SELECT count(*) FROM lesson_results WHERE semester_id = @Id AND day = @Day
            """, new { Id = id, Day = day }, cancellationToken: cancellationToken));
    }

    public async ValueTask DisposeAsync()
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await using var connection = await DataSource.OpenConnectionAsync(cleanup.Token);
            await connection.ExecuteAsync(new CommandDefinition($"""DROP SCHEMA IF EXISTS "{Schema}" CASCADE""",
                cancellationToken: cleanup.Token));
        }
        finally
        {
            await DataSource.DisposeAsync();
        }
    }
}

public sealed class Lab6HistoryPostgresTests : IAsyncLifetime
{
    private readonly Lab6HistoryTestDatabase _database = new();
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(25));
    private HistoryRepository Repository => _database.Repository;
    private CancellationToken Token => _deadline.Token;

    public Task InitializeAsync() => Repository.InitializeAsync(Token);

    [Lab6PostgresFact]
    public async Task SavesOutOfOrder_ReplayIsIdempotent_ConflictDoesNotChangeStoredResult()
    {
        var id = Guid.NewGuid();
        var first = Lesson(id, Subject.English);
        Assert.False(await Repository.SaveLessonAsync(first, Token));
        Assert.False(await Repository.SaveLessonAsync(first, Token));
        Assert.Equal(1, await _database.CountLessonsAsync(id, 0, Token));
        Assert.Null(await Repository.GetDayAsync(id, 0, Token));

        var conflict = first with { Outcome = first.Outcome with { Asked = true } };
        await Assert.ThrowsAsync<InvalidDataException>(() => Repository.SaveLessonAsync(conflict, Token));

        foreach (var subject in Subjects.Take(4))
        {
            Assert.False(await Repository.SaveLessonAsync(Lesson(id, subject), Token));
        }
        Assert.True(await Repository.SaveLessonAsync(Lesson(id, Subject.Physics), Token));
        await Repository.InitializeAsync(Token);

        var day = (await Repository.GetDayAsync(id, 0, Token))!;
        Assert.Equal(Subjects, day.Lessons.Select(lesson => lesson.Subject));
        Assert.Equal(first.Outcome, day.Lessons[^1]);
        Assert.True(await Repository.SaveLessonAsync(first, Token));
        Assert.Equal(6, await _database.CountLessonsAsync(id, 0, Token));
    }

    [Lab6PostgresFact]
    public async Task RejectsSkippingPreviousDayAndContinuingAfterExpulsion()
    {
        var id = Guid.NewGuid();
        var tomorrow = Lesson(id, Subject.Calculus, day: 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => Repository.SaveLessonAsync(tomorrow, Token));
        Assert.False(await Repository.SaveLessonAsync(Lesson(id, Subject.Calculus), Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => Repository.SaveLessonAsync(tomorrow, Token));
        Assert.True(await Repository.SaveLessonAsync(Lesson(id, Subject.LinearAlgebra, expelled: true), Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => Repository.SaveLessonAsync(tomorrow, Token));
        Assert.Equal(0, await _database.CountLessonsAsync(id, 1, Token));
    }

    [Lab6PostgresFact]
    public async Task KeepsPreviouslyStoredExtraRowOutsideCanonicalExpulsionPrefix()
    {
        var id = Guid.NewGuid();
        var extra = Lesson(id, Subject.Physics);
        Assert.False(await Repository.SaveLessonAsync(extra, Token));
        var expelled = Lesson(id, Subject.Calculus, expelled: true);
        Assert.True(await Repository.SaveLessonAsync(expelled, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => Repository.SaveLessonAsync(extra, Token));
        Assert.Equal(expelled.Outcome, Assert.Single((await Repository.GetDayAsync(id, 0, Token))!.Lessons));
        Assert.Equal(2, await _database.CountLessonsAsync(id, 0, Token));
    }

    [Lab6PostgresFact]
    public async Task RollbackRemovesBothWritesIfCompletingUpdateFails()
    {
        var id = Guid.NewGuid();
        await using var connection = await _database.DataSource.OpenConnectionAsync(Token);
        await connection.ExecuteAsync(new CommandDefinition("""
            CREATE FUNCTION fail_completion() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'test rollback';
            END;
            $$;
            CREATE TRIGGER fail_completion BEFORE UPDATE ON history_days
                FOR EACH ROW WHEN (NEW.completed) EXECUTE FUNCTION fail_completion();
            """, cancellationToken: Token));

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            Repository.SaveLessonAsync(Lesson(id, Subject.Calculus, expelled: true), Token));
        Assert.Equal("P0001", error.SqlState);

        var days = await connection.QuerySingleAsync<int>(new CommandDefinition(
            "SELECT count(*) FROM history_days WHERE semester_id = @Id", new { Id = id }, cancellationToken: Token));
        Assert.Equal(0, days);
        Assert.Equal(0, await _database.CountLessonsAsync(id, 0, Token));
    }

    [Lab6PostgresFact]
    public async Task ConcurrentLessonsSerializePerDayAndRetainAllSubjects()
    {
        var id = Guid.NewGuid();
        var results = await Task.WhenAll(Subjects.Select(subject => Repository.SaveLessonAsync(Lesson(id, subject), Token)));
        Assert.Single(results, completed => completed);
        Assert.Equal(Subjects, (await Repository.GetDayAsync(id, 0, Token))!.Lessons.Select(lesson => lesson.Subject));
    }

    public async Task DisposeAsync()
    {
        _deadline.Dispose();
        await _database.DisposeAsync();
    }
}
