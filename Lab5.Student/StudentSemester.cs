using System.Diagnostics;
using Csharp;
using Dapper;
using Npgsql;

namespace Lab5.Student;

internal sealed class StudentSemester : IAsyncDisposable
{
    public const string DefaultSchema = "lab6_student";
    private readonly NpgsqlConnection _connection;
    private readonly Guid _id;

    private StudentSemester(NpgsqlConnection connection, Guid id, Progress state)
    {
        _connection = connection;
        _id = id;
        State = state;
    }

    public Progress State { get; private set; }

    public static async Task<StudentSemester> OpenAsync(string connectionString, Guid id, bool resume, int? targetDays,
        CancellationToken cancellationToken, string schema = DefaultSchema)
    {
        // Сессия владеет блокировкой до закрытия TCP-соединения, в том числе при аварии процесса.
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema, Pooling = false };
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            var locked = await connection.QuerySingleAsync<bool>(new CommandDefinition(
                "SELECT pg_try_advisory_lock(hashtextextended(@Key, 0))",
                new { Key = $"{schema}:{id:D}" }, cancellationToken: cancellationToken));
            if (!locked)
            {
                throw new InvalidDataException($"Семестр {id} уже открыт другим Student.");
            }

            await InitializeAsync(connection, schema, cancellationToken);
            if (!resume)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO semesters (semester_id, target_days) VALUES (@Id, @TargetDays)",
                    new { Id = id, TargetDays = targetDays }, cancellationToken: cancellationToken));
            }

            var state = await connection.QuerySingleOrDefaultAsync<Progress>(new CommandDefinition("""
                SELECT target_days AS "TargetDays", next_day AS "NextDay", total_pleasure AS "TotalPleasure",
                    expelled AS "Expelled", pending_attendance AS "PendingAttendance"
                FROM semesters WHERE semester_id = @Id
                """, new { Id = id }, cancellationToken: cancellationToken));
            if (state is null)
            {
                throw new InvalidDataException($"Семестр {id} не найден в контрольных точках LAB6-06.");
            }

            if (targetDays is not null && state.TargetDays != targetDays)
            {
                throw new InvalidDataException($"Для семестра сохранена длительность {state.TargetDays} дн.");
            }

            return new StudentSemester(connection, id, state);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task SaveAttendanceAsync(int day, bool[] attendance, CancellationToken cancellationToken)
    {
        var changed = await _connection.ExecuteAsync(new CommandDefinition("""
            UPDATE semesters SET pending_attendance = @Attendance
            WHERE semester_id = @Id AND next_day = @Day AND status = 'active' AND pending_attendance IS NULL
            """, new { Id = _id, Day = day, Attendance = attendance }, cancellationToken: cancellationToken));
        if (changed != 1)
        {
            throw new InvalidDataException("Не удалось сохранить посещаемость текущего дня.");
        }

        State = State with { PendingAttendance = attendance };
        Activity.Current?.AddEvent(new ActivityEvent("student.checkpoint.attendance_saved"));
    }

    public async Task CompleteDayAsync(DaySimulationResult result, CancellationToken cancellationToken)
    {
        var changed = await _connection.ExecuteAsync(new CommandDefinition("""
            UPDATE semesters
            SET next_day = next_day + 1, total_pleasure = @TotalPleasure, expelled = @Expelled, pending_attendance = NULL
            WHERE semester_id = @Id AND next_day = @Day AND status = 'active' AND pending_attendance IS NOT NULL
            """, new { Id = _id, result.Day, result.TotalPleasure, result.Expelled }, cancellationToken: cancellationToken));
        if (changed != 1)
        {
            throw new InvalidDataException("Не удалось зафиксировать подтверждённый день.");
        }

        State = State with
        {
            NextDay = result.Day + 1, TotalPleasure = result.TotalPleasure, Expelled = result.Expelled,
            PendingAttendance = null
        };
        Activity.Current?.AddEvent(new ActivityEvent("student.checkpoint.day_committed"));
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private static async Task InitializeAsync(NpgsqlConnection connection, string schema, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended(@Schema, 0))", new { Schema = schema }, transaction,
            cancellationToken: cancellationToken));
        using var identifiers = new NpgsqlCommandBuilder();
        await connection.ExecuteAsync(new CommandDefinition($"""
            CREATE SCHEMA IF NOT EXISTS {identifiers.QuoteIdentifier(schema)};
            CREATE TABLE IF NOT EXISTS semesters (
                semester_id uuid PRIMARY KEY,
                target_days integer NOT NULL CHECK (target_days BETWEEN 1 AND 100),
                next_day integer NOT NULL DEFAULT 0 CHECK (next_day BETWEEN 0 AND target_days),
                total_pleasure integer NOT NULL DEFAULT 0 CHECK (total_pleasure >= 0),
                expelled boolean NOT NULL DEFAULT false CHECK (NOT expelled OR (next_day > 0 AND total_pleasure = 0)),
                pending_attendance boolean[],
                status text GENERATED ALWAYS AS (
                    CASE WHEN expelled THEN 'expelled' WHEN next_day = target_days THEN 'completed' ELSE 'active' END
                ) STORED,
                CHECK (pending_attendance IS NULL OR (
                    next_day < target_days AND NOT expelled AND array_ndims(pending_attendance) = 1
                    AND cardinality(pending_attendance) = 6 AND array_position(pending_attendance, NULL) IS NULL
                ))
            );
            """, transaction: transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    internal sealed record Progress
    {
        public int TargetDays { get; init; }
        public int NextDay { get; init; }
        public int TotalPleasure { get; init; }
        public bool Expelled { get; init; }
        public bool[]? PendingAttendance { get; init; }
        public bool IsActive => !Expelled && NextDay < TargetDays;
    }
}
