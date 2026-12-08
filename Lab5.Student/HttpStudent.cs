using System.Net.Http.Json;
using Csharp;
using Lab5.Contracts;

namespace Lab5.Student;

internal sealed class HttpStudent(
    Guid semesterId,
    ISkipStrategy strategy,
    HttpClient client,
    Uri historyUrl,
    IReadOnlyDictionary<Subject, Uri> teacherUrls)
{
    private static readonly Subject[] Subjects = Enum.GetValues<Subject>();
    private readonly StudentHistory _history = new();
    private int _pleasure;
    private bool _expelled;
    private bool[]? _attendance;

    public async Task<DaySimulationResult> SimulateDayAsync(CancellationToken cancellationToken = default)
    {
        var day = _history.Days.Count;
        if (_expelled || day >= SemesterRoutes.SemesterDays)
        {
            throw new InvalidOperationException("Семестр завершён.");
        }

        _attendance ??= strategy.DecideDay(day, _history);

        var attendance = _attendance;
        
        if (attendance is null || attendance.Length != Subjects.Length)
        {
            throw new ArgumentException("Стратегия должна вернуть решение для всех шести предметов.");
        }

        var lessons = new List<LessonOutcome>();
        var dayResult = new DayResult(day);
        
        foreach (var subject in Subjects)
        {
            var url = new Uri(teacherUrls[subject], SemesterRoutes.Lesson(semesterId, day));
            var request = new LessonRequest(attendance[(int)subject]);
            
            using var response = await SendWithRetryAsync(
                () => client.PostAsJsonAsync(url, request, cancellationToken), url, cancellationToken);
            
            var outcome = await response.Content.ReadFromJsonAsync<LessonOutcome>(cancellationToken);
            if (outcome is null || outcome.Subject != subject || outcome.Attended != request.Attended)
            {
                throw new InvalidDataException($"Преподаватель {subject} ({url}) вернул неожиданный ответ.");
            }

            lessons.Add(outcome);
            var lesson = new LessonResult(outcome.Attended, outcome.Asked);
            dayResult.Add(subject, lesson);
            if (lesson.CausesExpulsion)
            {
                break;
            }
        }

        var historyDayUrl = new Uri(historyUrl, SemesterRoutes.Day(semesterId, day));
        var outcomes = new DayOutcomes(lessons.ToArray());
        using var saved = await SendWithRetryAsync(
            () => client.PutAsJsonAsync(historyDayUrl, outcomes, cancellationToken), historyDayUrl, cancellationToken);

        var result = dayResult.GetSimulationResult(_pleasure);
        _history.Add(dayResult);
        _attendance = null;
        _pleasure = result.TotalPleasure;
        _expelled = result.Expelled;
        return result;
    }

    private static async Task<HttpResponseMessage> SendWithRetryAsync(Func<Task<HttpResponseMessage>> send, Uri url,
        CancellationToken cancellationToken)
    {
        const int attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var response = await send();
                if (response.IsSuccessStatusCode)
                {
                    return response;
                }

                using (response)
                {
                    response.EnsureSuccessStatusCode();
                }
            }
            catch (Exception ex) when (ex is HttpRequestException ||
                ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                if (attempt == attempts || ex is HttpRequestException { StatusCode: < System.Net.HttpStatusCode.InternalServerError })
                {
                    throw new HttpRequestException($"{url} — {ex.Message}", ex, (ex as HttpRequestException)?.StatusCode);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }
        }
    }
}
