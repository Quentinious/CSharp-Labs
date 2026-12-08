using Csharp;
using Lab5.Contracts;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
namespace Lab5.History;

public static class Program
{
    public static Task Main(string[] args) => Build(args).RunAsync();

    public static WebApplication Build(string[] args)
    {
        
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource =>
                resource.AddService("Lab5.History"))
            .WithTracing(tracing =>
                tracing.AddAspNetCoreInstrumentation()
                    .AddOtlpExporter(options =>
                    {
                        options.Endpoint = new Uri("http://localhost:4317");
                    }));

        var app = builder.Build();

        var history = new HistoryStore();

        app.MapPut(SemesterRoutes.DayRoute,
            (Guid id, int day, DayOutcomes outcomes) =>
            {
                if (!SemesterRoutes.IsValid(id, day) ||
                    !HistoryStore.IsValidDay(outcomes))
                {
                    return Results.BadRequest();
                }

                if (history.TrySaveDay(id, day, outcomes))
                {
                    return Results.NoContent();
                }

                return Results.Conflict();
            });

        app.MapGet(SemesterRoutes.DayRoute, (Guid id, int day) =>
        {
            if (!SemesterRoutes.IsValid(id, day))
            {
                return Results.BadRequest();
            }

            var outcomes = history.GetDay(id, day);

            if (outcomes == null)
            {
                return Results.NotFound();
            }

            return Results.Ok(outcomes);
        });

        app.MapGet(SemesterRoutes.PreviousRoute, (Guid id, int day, string subject) =>
        {
            if (!SemesterRoutes.IsValid(id, day) ||
                !Enum.TryParse<Subject>(subject, true, out var value) || !Enum.IsDefined(value))
            {
                return Results.BadRequest();
            }

            var outcome = day == 0 ? null : history.GetDay(id, day - 1)?.Lessons
                .FirstOrDefault(lesson => lesson.Subject == value);
            return outcome is null ? Results.NotFound() : Results.Ok(outcome);
        });

        return app;
    }
}
