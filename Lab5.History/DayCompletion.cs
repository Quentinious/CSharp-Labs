using Csharp;
using Lab5.Contracts;

namespace Lab5.History;

internal static class DayCompletion
{
    public static bool IsNewLesson(IReadOnlyDictionary<Subject, LessonOutcome> lessons, LessonOutcome incoming)
    {
        var exists = lessons.TryGetValue(incoming.Subject, out var stored);
        if (exists && stored != incoming)
        {
            throw new InvalidDataException($"Конфликт результата для предмета {incoming.Subject}.");
        }

        var expelledAt = FirstExpulsion(lessons.Values);
        if (expelledAt is not null && (int)incoming.Subject > (int)expelledAt.Value)
        {
            throw new InvalidDataException($"Занятие {incoming.Subject} находится после вылета на {expelledAt}.");
        }

        return !exists;
    }

    public static DayOutcomes? GetCompletedDay(IEnumerable<LessonOutcome> lessons)
    {
        var ordered = lessons.OrderBy(lesson => lesson.Subject).ToArray();
        var expelledAt = Array.FindIndex(ordered, lesson => lesson.CausesExpulsion);
        var day = new DayOutcomes(expelledAt < 0 ? ordered : ordered[..(expelledAt + 1)]);
        return HistoryStore.IsValidDay(day) ? day : null;
    }

    private static Subject? FirstExpulsion(IEnumerable<LessonOutcome> lessons) =>
        lessons.Where(lesson => lesson.CausesExpulsion).Min(lesson => (Subject?)lesson.Subject);
}
