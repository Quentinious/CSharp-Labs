namespace Csharp;

public class LessonResult
{
    public bool Attended { get; }
    public bool WasActuallyAsked { get; }
    internal bool CausesExpulsion => !Attended && WasActuallyAsked;

    public LessonResult(bool attended, bool wasActuallyAsked)
    {
        Attended = attended;
        WasActuallyAsked = wasActuallyAsked;
    }
}
