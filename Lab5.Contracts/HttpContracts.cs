using System.Text.Json.Serialization;
using Csharp;

namespace Lab5.Contracts;

public sealed record LessonRequest([property: JsonRequired] bool Attended);

public sealed record LessonOutcome(
    [property: JsonRequired, JsonConverter(typeof(JsonStringEnumConverter<Subject>))] Subject Subject,
    [property: JsonRequired] bool Attended,
    [property: JsonRequired] bool Asked)
{
    [JsonIgnore]
    public bool CausesExpulsion => !Attended && Asked;
}

public sealed record DayOutcomes([property: JsonRequired] LessonOutcome[] Lessons);

public static class SemesterRoutes
{
    public const string DayRoute = "/semesters/{id:guid}/days/{day:int}";
    public const string LessonRoute = DayRoute + "/lesson";
    public const string PreviousRoute = DayRoute + "/previous/{subject}";
    public const int SemesterDays = 100;

    public static bool IsValid(Guid id, int day) => id != Guid.Empty && day is >= 0 and < SemesterDays;

    public static string Day(Guid id, int day) => $"/semesters/{id:D}/days/{day}";
    public static string Lesson(Guid id, int day) => Day(id, day) + "/lesson";
    public static string Previous(Guid id, int day, Subject subject) => Day(id, day) + $"/previous/{subject}";
}
