using System.Net;
using System.Text.Json;
using Csharp;
using Lab5.Contracts;

namespace Lab5.Teacher;

internal sealed class TeacherLessons(Csharp.Teacher teacher, IRandomSource random)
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

        return Results.Ok(new LessonOutcome(teacher.Subject, request.Attended, asked));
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
