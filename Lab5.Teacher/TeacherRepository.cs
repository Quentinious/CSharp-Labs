using Csharp;
using Dapper;
using Lab5.Contracts;
using Npgsql;

namespace Lab5.Teacher;

internal sealed class TeacherRepository(string connectionString, string schema, Csharp.Teacher candidate)
    : IHostedService
{
    public const string DefaultSchema = "lab6_teacher";
    private readonly string _connectionString = new NpgsqlConnectionStringBuilder(connectionString)
        { SearchPath = schema }.ConnectionString;
    private Csharp.Teacher? _teacher;

    public Csharp.Teacher Teacher => _teacher ?? throw new InvalidOperationException("Teacher ещё не инициализирован.");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended(@Schema, 0))", new { Schema = schema }, transaction,
            cancellationToken: cancellationToken));
        using var identifiers = new NpgsqlCommandBuilder();
        await connection.ExecuteAsync(new CommandDefinition($"""
            CREATE SCHEMA IF NOT EXISTS {identifiers.QuoteIdentifier(schema)};
            CREATE TABLE IF NOT EXISTS teacher_profiles (
                subject integer PRIMARY KEY CHECK (subject BETWEEN 0 AND 5),
                rule integer NOT NULL CHECK (rule BETWEEN 0 AND 2),
                depend_a integer NOT NULL CHECK (depend_a BETWEEN 0 AND 5),
                depend_b integer NOT NULL CHECK (depend_b BETWEEN 0 AND 5 AND depend_b <> depend_a)
            );
            CREATE TABLE IF NOT EXISTS lesson_results (
                semester_id uuid NOT NULL,
                day integer NOT NULL CHECK (day BETWEEN 0 AND 99),
                subject integer NOT NULL REFERENCES teacher_profiles(subject),
                attended boolean NOT NULL,
                asked boolean NOT NULL,
                PRIMARY KEY (semester_id, day, subject)
            );
            """, transaction: transaction, cancellationToken: cancellationToken));

        var subject = (int)candidate.Subject;
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO teacher_profiles (subject, rule, depend_a, depend_b)
            VALUES (@Subject, @Rule, @DependA, @DependB) ON CONFLICT (subject) DO NOTHING
            """, new { Subject = subject, Rule = (int)candidate.Rule, DependA = (int)candidate.DependA,
                DependB = (int)candidate.DependB }, transaction, cancellationToken: cancellationToken));

        var profile = await connection.QuerySingleAsync<Csharp.Teacher>(new CommandDefinition("""
            SELECT subject AS "Subject", rule AS "Rule", depend_a AS "DependA", depend_b AS "DependB"
            FROM teacher_profiles WHERE subject = @Subject
            """, new { Subject = subject }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        _teacher = profile;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<LessonOutcome?> FindAsync(Guid id, int day, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        return await ReadAsync(connection, id, day, cancellationToken);
    }

    public async Task<LessonOutcome> SaveAsync(Guid id, int day, bool attended, Func<bool> decideAsked,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var subject = (int)candidate.Subject;
        // Короткая блокировка только для одного занятия. GET и публикация происходят вне транзакции.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock(hashtextextended(@Key, 0))",
            new { Key = FormattableString.Invariant($"{schema}:{id:D}:{day}:{subject}") }, transaction,
            cancellationToken: cancellationToken));
        var saved = await ReadAsync(connection, id, day, cancellationToken, transaction);
        if (saved is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return saved;
        }

        var outcome = new LessonOutcome(candidate.Subject, attended, decideAsked());
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO lesson_results (semester_id, day, subject, attended, asked)
            VALUES (@Id, @Day, @Subject, @Attended, @Asked)
            """, new { Id = id, Day = day, Subject = subject, outcome.Attended, outcome.Asked }, transaction,
            cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    private Task<LessonOutcome?> ReadAsync(NpgsqlConnection connection, Guid id, int day,
        CancellationToken cancellationToken, NpgsqlTransaction? transaction = null) =>
        connection.QuerySingleOrDefaultAsync<LessonOutcome>(new CommandDefinition("""
            SELECT subject AS "Subject", attended AS "Attended", asked AS "Asked"
            FROM lesson_results WHERE semester_id = @Id AND day = @Day AND subject = @Subject
            """, new { Id = id, Day = day, Subject = (int)candidate.Subject }, transaction,
            cancellationToken: cancellationToken));
}
