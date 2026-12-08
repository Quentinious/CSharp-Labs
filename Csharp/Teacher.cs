namespace Csharp;

enum TeacherRule
{
    Check50,
    DependA,
    XorAandB
}

class Teacher
{
    public Subject Subject { get; }
    public TeacherRule Rule { get; }

    public Subject DependA { get; }
    public Subject DependB { get; }

    public Teacher(Subject subject, TeacherRule rule, Subject dependA, Subject dependB)
    {
        Subject = subject;
        Rule = rule;
        DependA = dependA;
        DependB = dependB;
    }
    public double GetAskProbability(int day, StudentHistory history)
    {
        return GetAskProbability(day, subject => history.WasActuallyAsked(day - 1, subject));
    }

    private double GetAskProbability(int day, Func<Subject, bool> wasAskedYesterday)
    {
        if (Rule == TeacherRule.Check50)
        {
            return 0.5;
        }

        if (day == 0)
        {
            return 0.0;
        }

        if (Rule == TeacherRule.DependA)
        {
            var askedA = wasAskedYesterday(DependA);
            if (askedA)
            {
                return 1.0;
            }

            return 0.0;
        }

        var askedDependA = wasAskedYesterday(DependA);
        var askedDependB = wasAskedYesterday(DependB);
        return askedDependA != askedDependB ? 1.0 : 0.0;
    }

    public bool WillAsk(int day, StudentHistory history, IRandomSource rand)
    {
        return WillAsk(day, subject => history.WasActuallyAsked(day - 1, subject), rand);
    }

    internal bool WillAsk(int day, Func<Subject, bool> wasAskedYesterday, IRandomSource rand)
    {
        var probability = GetAskProbability(day, wasAskedYesterday);

        if (probability == 0.0)
        {
            return false;
        }
        
        if (Math.Abs(probability - 1.0) < 0.001)
        {
            return true;
        }

        return rand.Next(2) == 0;
    }
}
