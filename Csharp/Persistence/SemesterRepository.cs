using System.Data;
using Dapper;
using Npgsql;

namespace Csharp.Persistence;

internal sealed class SemesterRepository : ISemesterRepository
{
    private readonly string _connectionString;

    public SemesterRepository(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        using var stream = typeof(SemesterRepository).Assembly
            .GetManifestResourceStream("Csharp.Persistence.schema.sql")!;
        using var reader = new StreamReader(stream);
        var sql = await reader.ReadToEndAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(sql,
            transaction: transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task CreateAsync(SemesterState state, CancellationToken cancellationToken = default)
    {
        if (state.NextDay != 0 || state.Days.Count != 0 || state.Expelled || state.TotalPleasure != 0)
        {
            throw new ArgumentException("Новая сессия должна пустой быть");
        }
        if (state.Teachers.Length != 6 || state.Teachers.Select(t => t.Subject).Distinct().Count() != 6)
        {
            throw new ArgumentException("Нужны преподаватели для всех шести предметов.");
        }

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO semesters
                (id, created_at, status, next_day, total_pleasure, expelled,
                 random_state, observation_days, risk_threshold)
            VALUES (@Id, @CreatedAt, 'active', 0, 0, false, @RandomState, @ObservationDays, @RiskThreshold)
            """, new { state.Id, state.CreatedAt, state.RandomState, state.ObservationDays, state.RiskThreshold },
            transaction, cancellationToken: cancellationToken));

        for (var position = 0; position < state.Teachers.Length; position++)
        {
            var teacher = state.Teachers[position];

            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO semester_teachers (semester_id, subject, position, rule, depend_a, depend_b)
                VALUES (@Id, @Subject, @Position, @Rule, @DependA, @DependB)
                """, new
            {
                state.Id,
                teacher.Subject,
                Position = position,
                teacher.Rule,
                teacher.DependA,
                teacher.DependB
            }, transaction, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SaveDayAsync(Guid id, SavedDay day, long randomState,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var progress = await connection.QuerySingleOrDefaultAsync<ProgressRow>(new CommandDefinition("""
            SELECT next_day AS "NextDay", status AS "Status" FROM semesters WHERE id = @Id FOR UPDATE
            """, new { Id = id }, transaction, cancellationToken: cancellationToken));
        if (progress is null)
        {
            throw new InvalidOperationException($"Семестр {id} не найден.");
        }

        if (progress.Status != "active" || progress.NextDay != day.Lessons.Day)
        {
            throw new InvalidOperationException(
                "Семестр завершён или день уже записан другим процессом.");
        }

        if (day.Lessons.LessonCount < 1 || day.Lessons.LessonCount > 6 ||
            (!day.Expelled && day.Lessons.LessonCount != 6))
        {
            throw new ArgumentException("день должен содержать шесть занятий");
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO simulation_days (semester_id, day, total_pleasure, expelled)
            VALUES (@Id, @Day, @TotalPleasure, @Expelled)
            """, new { Id = id, day.Lessons.Day, day.TotalPleasure, day.Expelled },
            transaction, cancellationToken: cancellationToken));

        foreach (var (subject, lesson) in day.Lessons.Lessons)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO lesson_results (semester_id, day, subject, attended, was_actually_asked)
                VALUES (@Id, @Day, @Subject, @Attended, @WasActuallyAsked)
                """, new
            {
                Id = id,
                day.Lessons.Day,
                Subject = subject,
                lesson.Attended,
                lesson.WasActuallyAsked
            }, transaction, cancellationToken: cancellationToken));
        }

        var nextDay = day.Lessons.Day + 1;
        var status = day.Expelled ? "expelled" : nextDay == 100 ? "completed" : "active";

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE semesters SET next_day = @NextDay, total_pleasure = @TotalPleasure, expelled = @Expelled,
                random_state = @RandomState, status = @Status WHERE id = @Id
            """, new
        {
            Id = id,
            NextDay = nextDay,
            day.TotalPleasure,
            day.Expelled,
            RandomState = randomState,
            Status = status
        }, transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<SemesterState?> LoadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<SemesterRow>(new CommandDefinition("""
            SELECT created_at AS "CreatedAt", next_day AS "NextDay", total_pleasure AS "TotalPleasure",
                expelled AS "Expelled", random_state AS "RandomState", observation_days AS "ObservationDays",
                risk_threshold AS "RiskThreshold", random_version AS "RandomVersion" FROM semesters WHERE id = @Id
            """, new { Id = id }, transaction, cancellationToken: cancellationToken));
        if (row is null)
        {
            return null;
        }
        if (row.RandomVersion != 1)
        {
            throw new InvalidOperationException(
                "Неподдерживаемая версия генератора случайности.");
        }

        var teachers = (await connection.QueryAsync<Teacher>(new CommandDefinition("""
            SELECT subject AS "Subject", rule AS "Rule", depend_a AS "DependA", depend_b AS "DependB"
            FROM semester_teachers WHERE semester_id = @Id ORDER BY position
            """, new { Id = id }, transaction, cancellationToken: cancellationToken))).ToArray();
        if (teachers.Length != 6)
        {
            throw new InvalidOperationException("нужны шесть преподавателей.");
        }

        var state = new SemesterState
        {
            Id = id,
            CreatedAt = row.CreatedAt,
            NextDay = row.NextDay,
            TotalPleasure = row.TotalPleasure,
            Expelled = row.Expelled,
            RandomState = row.RandomState,
            ObservationDays = row.ObservationDays,
            RiskThreshold = row.RiskThreshold,
            Teachers = teachers
        };

        var days = await connection.QueryAsync<DayRow>(new CommandDefinition("""
            SELECT day AS "Day", total_pleasure AS "TotalPleasure", expelled AS "Expelled"
            FROM simulation_days WHERE semester_id = @Id ORDER BY day
            """, new { Id = id }, transaction, cancellationToken: cancellationToken));
        foreach (var day in days)
        {
            if (day.Day != state.Days.Count)
            {
                throw new InvalidOperationException("пропущен день истории.");
            }
            state.Days.Add(new SavedDay(new DayResult(day.Day), day.TotalPleasure, day.Expelled));
        }

        var lessons = await connection.QueryAsync<LessonRow>(new CommandDefinition("""
            SELECT day AS "Day", subject AS "Subject", attended AS "Attended", was_actually_asked AS "WasActuallyAsked"
            FROM lesson_results WHERE semester_id = @Id ORDER BY day, subject
            """, new { Id = id }, transaction, cancellationToken: cancellationToken));
        foreach (var lesson in lessons)
        {
            state.Days[lesson.Day].Lessons.Add(lesson.Subject,
                new LessonResult(lesson.Attended, lesson.WasActuallyAsked));
        }

        if (state.Days.Count != state.NextDay ||
            state.Days.Any(day =>
                day.Lessons.LessonCount == 0 ||
                (!day.Expelled && day.Lessons.LessonCount != 6)) ||
            (state.Days.Count > 0 &&
             (state.Days[^1].TotalPleasure != state.TotalPleasure ||
              state.Days[^1].Expelled != state.Expelled)))
        {
            throw new InvalidOperationException("Прогресс и история не совпадают.");
        }

        await transaction.CommitAsync(cancellationToken);
        return state;
    }

    public async Task<IReadOnlyList<Guid>> ListActiveAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        var ids = await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM semesters WHERE status = 'active' ORDER BY created_at, id",
            cancellationToken: cancellationToken));
        return ids.ToList();
    }

    
    private sealed record ProgressRow(int NextDay, string Status);

    private sealed record SemesterRow(DateTime CreatedAt, int NextDay, int TotalPleasure, bool Expelled,
        long RandomState, int ObservationDays, double RiskThreshold, int RandomVersion);

    private sealed record DayRow(int Day, int TotalPleasure, bool Expelled);

    private sealed record LessonRow(int Day, Subject Subject, bool Attended, bool WasActuallyAsked);
}
