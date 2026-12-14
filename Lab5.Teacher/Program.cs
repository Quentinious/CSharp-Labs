using Csharp;
using Lab5.Contracts;
using Lab6.Messaging;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RabbitMQ.Client;

namespace Lab5.Teacher;

public static class Program
{
    public static Task Main(string[] args) => Build(args).RunAsync();

    internal static WebApplication Build(
        string[] args,
        Csharp.Teacher? teacher = null,
        IRandomSource? random = null,
        string teacherSchema = TeacherRepository.DefaultSchema)
    {
        var builder = WebApplication.CreateBuilder(args);

        var mode = builder.Configuration["LabMode"] ?? "Http";
        var useQueues = mode.Equals("Queues", StringComparison.OrdinalIgnoreCase);
        if (!useQueues && !mode.Equals("Http", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("LabMode должен быть Http или Queues.");
        }

        var historyUrl = builder.Configuration["HistoryUrl"]
                         ?? (useQueues ? "http://127.0.0.1:5200" : "http://127.0.0.1:5100");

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

        if (useQueues)
        {
            var connectionString = builder.Configuration.GetConnectionString("Lab6Teacher")
                ?? builder.Configuration.GetConnectionString("Lab6History");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("Задайте ConnectionStrings__Lab6Teacher или ConnectionStrings__Lab6History.");
            }

            builder.Services.AddSingleton(new TeacherRepository(connectionString, teacherSchema, teacher));
            builder.Services.AddHostedService(services => services.GetRequiredService<TeacherRepository>());
            var rabbitOptions = ReadRabbitOptions(builder.Configuration);
            var queue = builder.Configuration["RabbitMq:LessonResultsQueue"] ?? RabbitMqTransport.LessonResultsQueue;
            ArgumentException.ThrowIfNullOrWhiteSpace(queue);
            builder.Services.AddSingleton(services =>
                new LessonPublisher(rabbitOptions, queue, services.GetRequiredService<ILogger<LessonPublisher>>()));
            builder.Services.AddHostedService(services => services.GetRequiredService<LessonPublisher>());
        }

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource =>
                resource.AddService($"Lab5.Teacher.{teacher.Subject}"))
            .WithTracing(tracing =>
                tracing.AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddSource(RabbitMQActivitySource.PublisherSourceName)
                    .AddOtlpExporter(options =>
                    {
                        options.Endpoint = new Uri("http://localhost:4317");
                    }));

        var app = builder.Build();

        var lessons = new TeacherLessons(
            teacher, random ?? new SystemRandomSource(), app.Services.GetService<LessonPublisher>(),
            app.Services.GetService<TeacherRepository>(), app.Services.GetRequiredService<ILogger<TeacherLessons>>());

        app.MapPost(SemesterRoutes.LessonRoute, lessons.AskAsync);

        return app;
    }

    private static RabbitMqOptions ReadRabbitOptions(IConfiguration configuration)
    {
        var rabbit = configuration.GetSection("RabbitMq");
        return new RabbitMqOptions
        {
            HostName = rabbit["HostName"] ?? configuration["LAB6_RABBITMQ_HOST"] ?? "127.0.0.1",
            Port = rabbit.GetValue<int?>("Port") ?? configuration.GetValue<int?>("LAB6_RABBITMQ_PORT") ?? 5672,
            VirtualHost = rabbit["VirtualHost"] ?? configuration["LAB6_RABBITMQ_VHOST"] ?? "/",
            UserName = rabbit["UserName"] ?? configuration["LAB6_RABBITMQ_USERNAME"]
                ?? throw new InvalidOperationException("Задайте LAB6_RABBITMQ_USERNAME или RabbitMq__UserName."),
            Password = rabbit["Password"] ?? configuration["LAB6_RABBITMQ_PASSWORD"]
                ?? throw new InvalidOperationException("Задайте LAB6_RABBITMQ_PASSWORD или RabbitMq__Password.")
        };
    }
}
