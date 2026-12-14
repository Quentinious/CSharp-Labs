using System.Net.Http.Json;
using Csharp;
using Lab5.Contracts;

namespace Lab5.Student;

internal sealed class HttpStudent(
    Guid semesterId,
    ISkipStrategy strategy,
    HttpClient client,
    Uri historyUrl,
    IReadOnlyDictionary<Subject, Uri> teacherUrls,
    DayCompletionConsumer? completion = null,
    StudentSemester? checkpoint = null)
{
    private static readonly Subject[] Subjects = Enum.GetValues<Subject>();
    private readonly StudentHistory _history = new();
    private int _pleasure;
    private bool _expelled;
    private bool[]? _attendance = checkpoint?.State.PendingAttendance;

    public async Task<DaySimulationResult> SimulateDayAsync(CancellationToken cancellationToken = default)
    {
        var day = _history.Days.Count;
        if (_expelled || day >= (checkpoint?.State.TargetDays ?? SemesterRoutes.SemesterDays))
        {
            throw new InvalidOperationException("Семестр завершён.");
        }

        var attendance = _attendance;
        if (attendance is null)
        {
            attendance = strategy.DecideDay(day, _history);
            if (attendance is null || attendance.Length != Subjects.Length)
            {
                throw new ArgumentException("Стратегия должна вернуть решение для всех шести предметов.");
            }

            if (checkpoint is not null)
            {
                await checkpoint.SaveAttendanceAsync(day, attendance, cancellationToken);
            }

            _attendance = attendance;
        }

        completion?.BeginDay(day);
        var lessons = completion is null ? new List<LessonOutcome>() : null;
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

            lessons?.Add(outcome);
            var lesson = new LessonResult(outcome.Attended, outcome.Asked);
            dayResult.Add(subject, lesson);
            if (lesson.CausesExpulsion)
            {
                break;
            }
        }

        if (completion is null)
        {
            var historyDayUrl = new Uri(historyUrl, SemesterRoutes.Day(semesterId, day));
            var outcomes = new DayOutcomes(lessons!.ToArray());
            using var saved = await SendWithRetryAsync(
                () => client.PutAsJsonAsync(historyDayUrl, outcomes, cancellationToken), historyDayUrl, cancellationToken);
        }
        else
        {
            await completion.WaitForDayCompletedAsync(day, cancellationToken);
        }

        var result = dayResult.GetSimulationResult(_pleasure);
        if (checkpoint is not null)
        {
            await checkpoint.CompleteDayAsync(result, cancellationToken);
        }

        _history.Add(dayResult);
        _attendance = null;
        _pleasure = result.TotalPleasure;
        _expelled = result.Expelled;
        return result;
    }

    public async Task RestoreHistoryAsync(CancellationToken cancellationToken)
    {
        if (checkpoint is null)
        {
            return;
        }

        var saved = checkpoint.State;
        for (int day = 0; day < saved.NextDay; day++)
        {
            var url = new Uri(historyUrl, SemesterRoutes.Day(semesterId, day));
            using var response = await SendWithRetryAsync(() => client.GetAsync(url, cancellationToken), url, cancellationToken);
            var outcomes = await response.Content.ReadFromJsonAsync<DayOutcomes>(cancellationToken);
            if (outcomes?.Lessons is not { Length: > 0 and <= 6 } lessons)
            {
                throw new InvalidDataException($"История вернула неполные результаты дня {day}.");
            }

            var restored = new DayResult(day);
            foreach (var lesson in lessons)
            {
                if (lesson is null || _expelled || lesson.Subject != Subjects[restored.LessonCount])
                {
                    throw new InvalidDataException($"История вернула неверный порядок занятий дня {day}.");
                }

                var result = new LessonResult(lesson.Attended, lesson.Asked);
                restored.Add(lesson.Subject, result);
                _expelled = result.CausesExpulsion;
            }

            if (_expelled ? day != saved.NextDay - 1 : restored.LessonCount != Subjects.Length)
            {
                throw new InvalidDataException($"История не соответствует сохранённому прогрессу дня {day}.");
            }

            _pleasure = restored.GetSimulationResult(_pleasure).TotalPleasure;
            _history.Add(restored);
        }

        if ((_pleasure, _expelled) != (saved.TotalPleasure, saved.Expelled))
        {
            throw new InvalidDataException("Сохранённый прогресс Student не совпадает с результатами History.");
        }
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
