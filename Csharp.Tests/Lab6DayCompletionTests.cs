using Lab5.History;
using static Csharp.Tests.Lab6HistorySamples;

namespace Csharp.Tests;

public sealed class Lab6DayCompletionTests
{
    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void Completion_RequiresSixDistinctSubjectsWithoutExpulsion(int count, bool completed)
    {
        var day = DayCompletion.GetCompletedDay(Subjects.Take(count).Select(subject => Outcome(subject)));
        Assert.Equal(completed, day is not null);
    }

    [Fact]
    public void Completion_SortsSubjectsThatArriveOutOfOrder()
    {
        var day = DayCompletion.GetCompletedDay(Subjects.Reverse().Select(subject => Outcome(subject)));
        Assert.Equal(Subjects, day!.Lessons.Select(lesson => lesson.Subject));
    }

    [Fact]
    public void IdenticalReplayDoesNotAddAnotherResult()
    {
        var first = Outcome(Subject.Calculus);
        var existing = new[] { first }.ToDictionary(lesson => lesson.Subject);
        Assert.False(DayCompletion.IsNewLesson(existing, first));
        Assert.Null(DayCompletion.GetCompletedDay(existing.Values));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void DifferentResultForSameSubjectIsRejected(bool attended, bool asked)
    {
        var first = Outcome(Subject.Calculus);
        var existing = new[] { first }.ToDictionary(lesson => lesson.Subject);
        Assert.Throws<InvalidDataException>(() =>
            DayCompletion.IsNewLesson(existing, first with { Attended = attended, Asked = asked }));
        Assert.Equal(first, existing[Subject.Calculus]);
    }

    [Theory]
    [InlineData(Subject.Calculus)]
    [InlineData(Subject.DiscreteMath)]
    public void ExpulsionRequiresOnlyThePrefixThroughThatSubject(Subject expelledAt)
    {
        var prefix = Subjects.Take((int)expelledAt + 1).Select(subject => Outcome(subject, subject == expelledAt)).ToArray();
        var day = DayCompletion.GetCompletedDay(prefix);
        Assert.Equal(prefix, day!.Lessons);
    }

    [Fact]
    public void EarlyExpulsionMessageWaitsForMissingEarlierLessons()
    {
        var third = Outcome(Subject.DiscreteMath, expelled: true);
        var first = Outcome(Subject.Calculus);
        var second = Outcome(Subject.LinearAlgebra);
        Assert.Null(DayCompletion.GetCompletedDay([third, first]));
        Assert.Equal(new[] { first, second, third }, DayCompletion.GetCompletedDay([third, first, second])!.Lessons);
    }

    [Fact]
    public void LessonAfterExpulsionIsRejectedEvenIfAnIdenticalRowWasBufferedEarlier()
    {
        var first = Outcome(Subject.Calculus, expelled: true);
        var extra = Outcome(Subject.English);
        var existing = new[] { first, extra }.ToDictionary(lesson => lesson.Subject);
        Assert.Throws<InvalidDataException>(() => DayCompletion.IsNewLesson(existing, Outcome(Subject.Physics)));
        Assert.Throws<InvalidDataException>(() => DayCompletion.IsNewLesson(existing, extra));
        Assert.Equal(first, Assert.Single(DayCompletion.GetCompletedDay(existing.Values)!.Lessons));
        Assert.Equal(2, existing.Count);
    }
}
