using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lab5.Contracts;

public sealed record LessonRecorded(
    [property: JsonRequired] Guid SemesterId,
    [property: JsonRequired] int Day,
    [property: JsonRequired] LessonOutcome Outcome) : IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonIgnore]
    public string MessageId
    {
        get
        {
            Validate();
            return FormattableString.Invariant($"lesson-recorded:{SemesterId:D}:{Day}:{Outcome.Subject}");
        }
    }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (!SemesterRoutes.IsValid(SemesterId, Day))
        {
            throw new JsonException("Укажите непустой идентификатор семестра и день от 0 до 99.");
        }

        if (Outcome is null || !Enum.IsDefined(Outcome.Subject))
        {
            throw new JsonException("Укажите результат занятия с одним из шести предметов.");
        }
    }
}

public sealed record DayCompleted(
    [property: JsonRequired] Guid SemesterId,
    [property: JsonRequired] int Day) : IJsonOnDeserialized, IJsonOnSerializing
{
    [JsonIgnore]
    public string MessageId
    {
        get
        {
            Validate();
            return FormattableString.Invariant($"day-completed:{SemesterId:D}:{Day}");
        }
    }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (!SemesterRoutes.IsValid(SemesterId, Day))
        {
            throw new JsonException("Укажите непустой идентификатор семестра и день от 0 до 99.");
        }
    }
}
