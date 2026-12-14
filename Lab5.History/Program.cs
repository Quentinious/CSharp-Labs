using Csharp;
using Lab5.Contracts;
using Lab6.Messaging;
using Npgsql;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RabbitMQ.Client;
namespace Lab5.History;

public static class Program
{
    public static Task Main(string[] args) => Build(args).RunAsync();

    public static WebApplication Build(string[] args) => Build(args, HistoryRepository.DefaultSchema);

    internal static WebApplication Build(string[] args, string schema)
    {
        var builder = WebApplication.CreateBuilder(args);
        var mode = builder.Configuration["LabMode"] ?? "Http";
        var useQueues = mode.Equals("Queues", StringComparison.OrdinalIgnoreCase);
        if (!useQueues && !mode.Equals("Http", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("LabMode должен быть Http или Queues.");
        }

        if (useQueues)
        {
            var connectionString = builder.Configuration.GetConnectionString("Lab6History");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("Задайте ConnectionStrings__Lab6History.");
            }

            var options = ReadRabbitOptions(builder.Configuration);
            var queue = builder.Configuration["RabbitMq:LessonResultsQueue"] ?? RabbitMqTransport.LessonResultsQueue;
            ArgumentException.ThrowIfNullOrWhiteSpace(queue);
            builder.Services.AddSingleton(_ => HistoryRepository.CreateDataSource(connectionString, schema));
            builder.Services.AddSingleton(services => new HistoryRepository(services.GetRequiredService<NpgsqlDataSource>(),
                schema, services.GetRequiredService<ILogger<HistoryRepository>>()));
            builder.Services.AddHostedService(services => new LessonResultConsumer(
                services.GetRequiredService<HistoryRepository>(), options, queue,
                services.GetRequiredService<ILogger<LessonResultConsumer>>()));
        }

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource =>
                resource.AddService(useQueues ? "Lab6.History" : "Lab5.History"))
            .WithTracing(tracing =>
                tracing.AddAspNetCoreInstrumentation()
                    .AddSource(LessonResultConsumer.ActivitySourceName)
                    .AddSource(RabbitMQActivitySource.PublisherSourceName, RabbitMQActivitySource.SubscriberSourceName)
                    .AddOtlpExporter(options =>
                    {
                        options.Endpoint = new Uri("http://localhost:4317");
                    }));

        var app = builder.Build();

        Func<Guid, int, CancellationToken, Task<DayOutcomes?>> readDay;
        if (useQueues)
        {
            readDay = app.Services.GetRequiredService<HistoryRepository>().GetDayAsync;
        }
        else
        {
            var history = new HistoryStore();
            readDay = (id, day, _) => Task.FromResult(history.GetDay(id, day));
            app.MapPut(SemesterRoutes.DayRoute, (Guid id, int day, DayOutcomes outcomes) =>
            {
                if (!SemesterRoutes.IsValid(id, day) || !HistoryStore.IsValidDay(outcomes))
                {
                    return Results.BadRequest();
                }

                return history.TrySaveDay(id, day, outcomes) ? Results.NoContent() : Results.Conflict();
            });
        }

        app.MapGet(SemesterRoutes.DayRoute, async (Guid id, int day, CancellationToken cancellationToken) =>
        {
            if (!SemesterRoutes.IsValid(id, day))
            {
                return Results.BadRequest();
            }

            var outcomes = await readDay(id, day, cancellationToken);

            if (outcomes == null)
            {
                return Results.NotFound();
            }

            return Results.Ok(outcomes);
        });

        app.MapGet(SemesterRoutes.PreviousRoute, async (Guid id, int day, string subject, CancellationToken cancellationToken) =>
        {
            if (!SemesterRoutes.IsValid(id, day) ||
                !Enum.TryParse<Subject>(subject, true, out var value) || !Enum.IsDefined(value))
            {
                return Results.BadRequest();
            }

            var previous = day == 0 ? null : await readDay(id, day - 1, cancellationToken);
            var outcome = previous?.Lessons.FirstOrDefault(lesson => lesson.Subject == value);
            return outcome is null ? Results.NotFound() : Results.Ok(outcome);
        });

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
