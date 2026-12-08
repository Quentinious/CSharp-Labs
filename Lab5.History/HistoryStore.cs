using Csharp;
using Lab5.Contracts;

namespace Lab5.History;

internal sealed class HistoryStore
{
    private static readonly Subject[] Subjects = Enum.GetValues<Subject>();
    private readonly Dictionary<(Guid Id, int Day), DayOutcomes> _days = new();
    private readonly object _lock = new();

    public static bool IsValidDay(DayOutcomes outcomes)
    {
        var lessons = outcomes.Lessons;

        if (lessons == null ||
            lessons.Length == 0 ||
            lessons.Length > Subjects.Length)
        {
            return false;
        }

        for (var i = 0; i < lessons.Length; i++)
        {
            var lesson = lessons[i];
            if (lesson is null || lesson.Subject != Subjects[i])
            {
                return false;
            }

            if (lesson.CausesExpulsion)
            {
                return i == lessons.Length - 1;
            }
        }

        return lessons.Length == Subjects.Length;
    }

    public bool TrySaveDay(Guid id, int day, DayOutcomes outcomes)
    {
        lock (_lock)
        {
            if (_days.TryGetValue((id, day), out var existing))
            {
                return existing.Lessons.SequenceEqual(outcomes.Lessons);
            }

            if (day > 0)
            {
                if (!_days.TryGetValue((id, day - 1), out var previous))
                {
                    return false;
                }

                if (previous.Lessons[^1].CausesExpulsion)
                {
                    return false;
                }
            }

            _days.Add((id, day), outcomes);
            return true;
        }
    }

    public DayOutcomes? GetDay(Guid id, int day)
    {
        lock (_lock)
        {
            return _days.GetValueOrDefault((id, day));
        }
    }
}
