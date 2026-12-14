using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Csharp;
using Lab5.Contracts;
using Npgsql;

namespace Lab5.Teacher;

internal sealed class TeacherLessons(Csharp.Teacher candidate, IRandomSource random, LessonPublisher? publisher,
    TeacherRepository? repository, ILogger<TeacherLessons> logger)
{
    private readonly Dictionary<(Guid Id, int Day), bool> _randomOutcomes = new();
    private readonly object _lock = new();

    public async Task<IResult> AskAsync(Guid id, int day, LessonRequest request, IHttpClientFactory clients,
        CancellationToken cancellationToken)
    {
        if (!SemesterRoutes.IsValid(id, day))
        {
            return Results.BadRequest();
        }

        if (repository is not null)
        {
            var activity = Activity.Current;
            activity?.SetTag("semester.id", id.ToString("D"));
            activity?.SetTag("semester.day", day);
            activity?.SetTag("lesson.subject", candidate.Subject.ToString());
            try
            {
                var saved = await repository.FindAsync(id, day, cancellationToken);
                if (saved is not null)
                {
                    activity?.AddEvent(new ActivityEvent("teacher.result.reused"));
                    return await PublishOutcomeAsync(publisher!, id, day, request, saved, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
            {
                return StorageUnavailable(id, day, ex);
            }
        }

        var teacher = repository?.Teacher ?? candidate;
        if (repository is not null && teacher.Rule == TeacherRule.Check50)
        {
            return await SaveAndPublishAsync(repository, id, day, request, () =>
            {
                lock (_lock)
                {
                    return teacher.WillAsk(day, NoPreviousLesson, random);
                }
            }, cancellationToken);
        }

        bool asked;
        if (teacher.Rule == TeacherRule.Check50)
        {
            lock (_lock)
            {
                if (!_randomOutcomes.TryGetValue((id, day), out asked))
                {
                    asked = teacher.WillAsk(day, NoPreviousLesson, random);
                    _randomOutcomes.Add((id, day), asked);
                }
            }
        }
        else if (day == 0)
        {
            asked = teacher.WillAsk(day, NoPreviousLesson, random);
        }
        else
        {
            using var history = clients.CreateClient("History");
            try
            {
                var first = await GetPreviousAsync(history, id, day, teacher.DependA, cancellationToken);
                var second = teacher.Rule == TeacherRule.XorAandB
                    ? await GetPreviousAsync(history, id, day, teacher.DependB, cancellationToken)
                    : first;
                if (first is null || second is null)
                {
                    return Results.Problem("Нет требуемого результата предыдущего дня.", statusCode: 409);
                }

                asked = teacher.WillAsk(day, subject => subject == teacher.DependA ? first.Value : second.Value, random);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return Results.Problem("Сервис Истории недоступен или вернул некорректный ответ.", statusCode: 503);
            }
        }

        if (repository is null)
        {
            return Results.Ok(new LessonOutcome(teacher.Subject, request.Attended, asked));
        }

        return await SaveAndPublishAsync(repository, id, day, request, () => asked, cancellationToken);
    }

    private async Task<IResult> SaveAndPublishAsync(TeacherRepository store, Guid id, int day, LessonRequest request,
        Func<bool> decideAsked, CancellationToken cancellationToken)
    {
        LessonOutcome outcome;
        try
        {
            outcome = await store.SaveAsync(id, day, request.Attended, decideAsked, cancellationToken);
            Activity.Current?.AddEvent(new ActivityEvent("teacher.result.committed"));
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            return StorageUnavailable(id, day, ex);
        }

        return await PublishOutcomeAsync(publisher!, id, day, request, outcome, cancellationToken);
    }

    private IResult StorageUnavailable(Guid id, int day, Exception error)
    {
        logger.LogWarning("Хранилище Teacher недоступно для семестра {SemesterId}, дня {Day}. Ошибка {Type}.",
            id, day, error.GetType().Name);
        return Results.Problem("Не удалось прочитать или сохранить результат занятия в PostgreSQL.", statusCode: 503);
    }

    private static async Task<IResult> PublishOutcomeAsync(LessonPublisher publisher, Guid id, int day,
        LessonRequest request, LessonOutcome outcome, CancellationToken cancellationToken)
    {
        if (outcome.Attended != request.Attended)
        {
            return Results.Problem("Для этого занятия уже сохранено другое решение о посещении.", statusCode: 409);
        }

        var message = new LessonRecorded(id, day, outcome);
        if (!await publisher.TryPublishAsync(message, cancellationToken))
        {
            return Results.Problem("RabbitMQ не подтвердил публикацию результата занятия.", statusCode: 503);
        }

        return Results.Ok(outcome);
    }

    private static bool NoPreviousLesson(Subject _) =>
        throw new InvalidOperationException("Для этого опроса предыдущий день не требуется.");

    private static async Task<bool?> GetPreviousAsync(HttpClient history, Guid id, int day, Subject subject,
        CancellationToken cancellationToken)
    {
        using var response = await history.GetAsync(SemesterRoutes.Previous(id, day, subject), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var outcome = await response.Content.ReadFromJsonAsync<LessonOutcome>(cancellationToken);
        if (outcome is null || outcome.Subject != subject)
        {
            throw new JsonException("История вернула результат другого предмета или пустой ответ.");
        }

        return outcome.Asked;
    }
}
