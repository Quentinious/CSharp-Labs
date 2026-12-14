using Csharp;
using Dapper;
using Lab5.Contracts;
using Npgsql;

namespace Lab5.History;

internal sealed class HistoryRepository(NpgsqlDataSource database, string schema, ILogger<HistoryRepository> logger)
{
    public const string DefaultSchema = "lab6_history";

    public static NpgsqlDataSource CreateDataSource(string connectionString, string schema)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };
        return NpgsqlDataSource.Create(settings.ConnectionString);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var assembly = typeof(HistoryRepository).Assembly;
        using var schemaResource = assembly.GetManifestResourceStream("Lab5.History.schema.lab6.sql")
            ?? throw new InvalidOperationException("Не найден SQL для схемы истории ЛР №6.");
        using var reader = new StreamReader(schemaResource);
        var sql = await reader.ReadToEndAsync(cancellationToken);

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        using var identifiers = new NpgsqlCommandBuilder();
        var schemaIdentifier = identifiers.QuoteIdentifier(schema);
        await connection.ExecuteAsync(new CommandDefinition($"CREATE SCHEMA IF NOT EXISTS {schemaIdentifier}",
            transaction: transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(sql,
            transaction: transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> SaveLessonAsync(LessonRecorded message, CancellationToken cancellationToken)
    {
        // Вычисление MessageId проверяет ключ и результат занятия по правилам контракта.
        _ = message.MessageId;
        var dayKey = new { message.SemesterId, message.Day };
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        if (message.Day > 0)
        {
            var canContinue = await connection.QuerySingleOrDefaultAsync<bool>(new CommandDefinition("""
                SELECT completed AND NOT expelled FROM history_days WHERE semester_id = @SemesterId AND day = @Day
                """, new { message.SemesterId, Day = message.Day - 1 }, transaction, cancellationToken: cancellationToken));
            if (!canContinue)
            {
                throw new InvalidDataException("Предыдущий день отсутствует, ещё открыт или закончился вылетом.");
            }
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO history_days (semester_id, day) VALUES (@SemesterId, @Day) ON CONFLICT DO NOTHING
            """, dayKey, transaction, cancellationToken: cancellationToken));
        var completed = await connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT completed FROM history_days WHERE semester_id = @SemesterId AND day = @Day FOR UPDATE
            """, dayKey, transaction, cancellationToken: cancellationToken));
        var rows = await connection.QueryAsync<LessonOutcome>(new CommandDefinition("""
            SELECT subject AS "Subject", attended AS "Attended", asked AS "Asked"
            FROM lesson_results WHERE semester_id = @SemesterId AND day = @Day
            """, dayKey, transaction, cancellationToken: cancellationToken));
        var lessons = rows.ToDictionary(lesson => lesson.Subject);

        if (!DayCompletion.IsNewLesson(lessons, message.Outcome))
        {
            await transaction.CommitAsync(cancellationToken);
            return completed;
        }

        if (completed)
        {
            throw new InvalidDataException("Нельзя добавлять занятие к завершённому дню.");
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO lesson_results (semester_id, day, subject, attended, asked)
            VALUES (@SemesterId, @Day, @Subject, @Attended, @Asked)
            """, new
        {
            message.SemesterId,
            message.Day,
            Subject = (int)message.Outcome.Subject,
            message.Outcome.Attended,
            message.Outcome.Asked
        }, transaction, cancellationToken: cancellationToken));
        lessons.Add(message.Outcome.Subject, message.Outcome);

        var finishedDay = DayCompletion.GetCompletedDay(lessons.Values);
        if (finishedDay is not null)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE history_days SET completed = TRUE, expelled = @Expelled WHERE semester_id = @SemesterId AND day = @Day
                """, new { message.SemesterId, message.Day, Expelled = finishedDay.Lessons[^1].CausesExpulsion },
                transaction, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);

        if (message.Outcome.CausesExpulsion)
        {
            foreach (var subject in lessons.Keys.Where(subject => (int)subject > (int)message.Outcome.Subject))
            {
                logger.LogWarning("Семестр {SemesterId}, день {Day}: ранее сохранённый {Subject} находится после вылета на {ExpulsionSubject}.",
                    message.SemesterId, message.Day, subject, message.Outcome.Subject);
            }
        }

        return finishedDay is not null;
    }

    public async Task<DayOutcomes?> GetDayAsync(Guid id, int day, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var lessons = await connection.QueryAsync<LessonOutcome>(new CommandDefinition("""
            SELECT r.subject AS "Subject", r.attended AS "Attended", r.asked AS "Asked"
            FROM lesson_results r
            JOIN history_days d USING (semester_id, day)
            WHERE d.semester_id = @Id AND d.day = @Day AND d.completed
            """, new { Id = id, Day = day }, cancellationToken: cancellationToken));

        return DayCompletion.GetCompletedDay(lessons);
    }
}
