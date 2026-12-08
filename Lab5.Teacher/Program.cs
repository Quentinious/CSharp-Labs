using Csharp;
using Lab5.Contracts;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Lab5.Teacher;

public static class Program
{
    public static Task Main(string[] args) => Build(args).RunAsync();

    internal static WebApplication Build(
        string[] args,
        Csharp.Teacher? teacher = null,
        IRandomSource? random = null)
    {
        var builder = WebApplication.CreateBuilder(args);

        var historyUrl = builder.Configuration["HistoryUrl"]
                         ?? "http://127.0.0.1:5100";

        if (teacher is null)
        {
            if (!Enum.TryParse<Subject>(
                    builder.Configuration["Subject"],
                    true,
                    out var subject) ||
                !Enum.IsDefined(subject))
            {
                throw new ArgumentException(
                    "Укажите предмет через --Subject, например --Subject Calculus.");
            }

            teacher = new TeacherFactory(new SystemRandomSource())
                .CreateTeachers()[(int)subject];
        }

        builder.Services.AddHttpClient("History", client =>
        {
            client.BaseAddress = new Uri(historyUrl);
            client.Timeout = TimeSpan.FromMinutes(10);
        });

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource =>
                resource.AddService($"Lab5.Teacher.{teacher.Subject}"))
            .WithTracing(tracing =>
                tracing.AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddOtlpExporter(options =>
                    {
                        options.Endpoint = new Uri("http://localhost:4317");
                    }));

        var app = builder.Build();

        var lessons = new TeacherLessons(
            teacher, random ?? new SystemRandomSource());

        app.MapPost(SemesterRoutes.LessonRoute, lessons.AskAsync);

        return app;
    }
}