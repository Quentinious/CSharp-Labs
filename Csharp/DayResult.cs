namespace Csharp;

public class DayResult
{
    private readonly Dictionary<Subject, LessonResult> _lessons = new();

    public int Day { get; }
    public int LessonCount => _lessons.Count;
    public IReadOnlyDictionary<Subject, LessonResult> Lessons => _lessons;

    public DayResult(int day)
    {
        Day = day;
    }

    public void Add(Subject subject, LessonResult result)
    {
        _lessons.Add(subject, result);
    }

    public LessonResult GetLesson(Subject subject)
    {
        return _lessons[subject];
    }

    internal DaySimulationResult GetSimulationResult(int previousPleasure)
    {
        if (_lessons.Values.Any(lesson => lesson.CausesExpulsion))
        {
            return new DaySimulationResult(Day, 0, 0, true);
        }

        var pleasure = previousPleasure + 1 + _lessons.Values.Count(lesson => !lesson.Attended);
        return new DaySimulationResult(Day, pleasure, (double)pleasure / (Day + 1), false);
    }
}
