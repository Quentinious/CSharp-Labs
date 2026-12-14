using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Csharp;
using Lab5.Contracts;
using Lab6.Messaging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Lab5.Student;

internal static class Program
{
    private const string SimulationSource = "Lab5.Student.Simulation";
    private static readonly ActivitySource Activities = new(SimulationSource);
    public static async Task<int> Main(string[] args)
    {
        if (!TryReadArguments(args, out int? requestedDays, out bool useQueues, out Guid? resume))
        {
            Console.Error.WriteLine($"Использование: [число дней от 1 до {SemesterRoutes.SemesterDays}] " +
                "[--LabMode Http|Queues] [--Resume UUID, только Queues].");
            return 1;
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += stop;

        var id = resume ?? Guid.NewGuid();
        var day = 0;
        try
        {
            using var tracerProvider = Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(
                    ResourceBuilder.CreateDefault()
                        .AddService(useQueues ? "Lab6.Student" : "Lab5.Student"))
                .AddSource(SimulationSource, DayCompletionConsumer.ActivitySourceName,
                    RabbitMQActivitySource.SubscriberSourceName)
                .AddHttpClientInstrumentation()
                .AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri("http://localhost:4317");
                })
                .Build();
            using var recovery = resume.HasValue ? Activities.StartActivity("ResumeSemester") : null;
            recovery?.SetTag("semester.id", id.ToString("D"));
            var days = requestedDays ?? SemesterRoutes.SemesterDays;
            await using var checkpoint = useQueues
                ? await StudentSemester.OpenAsync(ReadConnectionString(), id, resume.HasValue,
                    resume.HasValue ? requestedDays : days, cancellation.Token)
                : null;
            if (checkpoint is not null)
            {
                day = checkpoint.State.NextDay;
                days = checkpoint.State.TargetDays;
                recovery?.SetTag("semester.day", day);
                recovery?.SetTag("student.total_pleasure", checkpoint.State.TotalPleasure);
                recovery?.SetTag("student.expelled", checkpoint.State.Expelled);
                if (!checkpoint.State.IsActive)
                {
                    Console.WriteLine($"Семестр: {id}. Уже завершён. Дней: {day}. " +
                        $"Удовольствие: {checkpoint.State.TotalPleasure}. Вылет: {checkpoint.State.Expelled}.");
                    return 0;
                }

                Console.WriteLine($"Семестр: {id}");
            }

            var path = Path.Combine(AppContext.BaseDirectory, useQueues ? "lab6.settings.json" : "lab5.settings.json");
            await using var file = File.OpenRead(path);
            var settings = await JsonSerializer.DeserializeAsync<StudentSettings>(file, JsonSerializerOptions.Web,
                cancellation.Token) ?? throw new InvalidDataException("Файл конфигурации пуст.");
            var subjects = Enum.GetValues<Subject>();
            if (settings.HistoryUrl is not { IsAbsoluteUri: true } || settings.Teachers is null ||
                subjects.Any(subject =>
                    !settings.Teachers.TryGetValue(subject, out var url) || url is not { IsAbsoluteUri: true }))
            {
                throw new InvalidDataException("Задайте абсолютные адреса Истории и всех шести преподавателей.");
            }

            Console.WriteLine("Ожидание готовности сервисов...");
            var addresses = subjects.Select(subject => settings.Teachers[subject]).Prepend(settings.HistoryUrl);
            await WaitForServicesAsync(addresses, cancellation.Token);
            await using var completion = useQueues
                ? await DayCompletionConsumer.StartAsync(id, ReadRabbitOptions(), cancellation.Token, firstDay: day)
                : null;
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            var student = new HttpStudent(id, new StudentStrategy(), client, settings.HistoryUrl, settings.Teachers,
                completion, checkpoint);
            if (resume.HasValue)
            {
                await student.RestoreHistoryAsync(cancellation.Token);
                recovery?.Stop();
                Console.WriteLine($"Восстановление семестра {id} с дня {day}.");
            }
            else if (!useQueues)
            {
                Console.WriteLine($"Семестр: {id}");
            }

            for (; day < days; day++)
            {
                using var activity = Activities.StartActivity("SimulateDay");

                activity?.SetTag("semester.id", id.ToString());
                activity?.SetTag("semester.day", day);

                var result = await student.SimulateDayAsync(cancellation.Token);

                activity?.SetTag("student.total_pleasure", result.TotalPleasure);
                activity?.SetTag("student.expelled", result.Expelled);

                Console.WriteLine(
                    $"День {result.Day}. Удовольствие: {result.TotalPleasure}. " +
                    $"Среднее: {result.AveragePleasure:F2}. Вылет: {result.Expelled}.");

                if (result.Expelled)
                {
                    return 0;
                }
            }

            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Семестр {id}. Остановка на дне {day}.");
            return 130;
        }
        catch (NpgsqlException ex)
        {
            Console.Error.WriteLine($"Семестр {id}. Ошибка PostgreSQL на дне {day} ({ex.GetType().Name}).");
            return 1;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or SocketException
                                   or OperationCanceledException or InvalidDataException or OperationInterruptedException
                                   or TimeoutException)
        {
            Console.Error.WriteLine($"Семестр {id}. День {day} не подтверждён. {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= stop;
        }
    }

    private static bool TryReadArguments(string[] args, out int? days, out bool useQueues, out Guid? resume)
    {
        days = null;
        useQueues = false;
        resume = null;
        var mode = Environment.GetEnvironmentVariable("LabMode") ?? "Http";
        var hasMode = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--LabMode", StringComparison.OrdinalIgnoreCase))
            {
                if (hasMode || ++i == args.Length)
                {
                    return false;
                }

                mode = args[i];
                hasMode = true;
            }
            else if (args[i].Equals("--Resume", StringComparison.OrdinalIgnoreCase))
            {
                if (resume.HasValue || ++i == args.Length || !Guid.TryParse(args[i], out var id) || id == Guid.Empty)
                {
                    return false;
                }

                resume = id;
            }
            else
            {
                if (days.HasValue || !int.TryParse(args[i], out var parsed) ||
                    parsed is < 1 or > SemesterRoutes.SemesterDays)
                {
                    return false;
                }

                days = parsed;
            }
        }

        useQueues = mode.Equals("Queues", StringComparison.OrdinalIgnoreCase);
        return useQueues || !resume.HasValue && mode.Equals("Http", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Lab6Student")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__Lab6History");
        return string.IsNullOrWhiteSpace(connectionString)
            ? throw new InvalidDataException("Задайте ConnectionStrings__Lab6Student или ConnectionStrings__Lab6History.")
            : connectionString;
    }

    private static RabbitMqOptions ReadRabbitOptions()
    {
        var portText = Environment.GetEnvironmentVariable("RabbitMq__Port")
            ?? Environment.GetEnvironmentVariable("LAB6_RABBITMQ_PORT") ?? "5672";
        if (!int.TryParse(portText, out int port) || port is < 1 or > 65535)
        {
            throw new InvalidDataException("Задайте допустимый порт RabbitMQ.");
        }

        var options = new RabbitMqOptions
        {
            HostName = Environment.GetEnvironmentVariable("RabbitMq__HostName")
                ?? Environment.GetEnvironmentVariable("LAB6_RABBITMQ_HOST") ?? "127.0.0.1",
            Port = port,
            VirtualHost = Environment.GetEnvironmentVariable("RabbitMq__VirtualHost")
                ?? Environment.GetEnvironmentVariable("LAB6_RABBITMQ_VHOST") ?? "/",
            UserName = Environment.GetEnvironmentVariable("RabbitMq__UserName")
                ?? Environment.GetEnvironmentVariable("LAB6_RABBITMQ_USERNAME") ?? "",
            Password = Environment.GetEnvironmentVariable("RabbitMq__Password")
                ?? Environment.GetEnvironmentVariable("LAB6_RABBITMQ_PASSWORD") ?? ""
        };
        if (string.IsNullOrWhiteSpace(options.UserName) || string.IsNullOrEmpty(options.Password) ||
            string.IsNullOrWhiteSpace(options.HostName) || string.IsNullOrWhiteSpace(options.VirtualHost))
        {
            throw new InvalidDataException("Проверьте адрес, vhost и учётные данные RabbitMQ в локальном окружении.");
        }

        return options;
    }

    private static async Task WaitForServicesAsync(IEnumerable<Uri> addresses, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));

        foreach (var address in addresses)
        {
            try
            {
                while (true)
                {
                    try
                    {
                        using var connection = new TcpClient();
                        await connection.ConnectAsync(address.IdnHost, address.Port, deadline.Token);
                        break;
                    }
                    catch (SocketException)
                    {
                        await Task.Delay(150, deadline.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException($"Сервис по адресу {address} недоступен. Проверьте, что он запущен.");
            }
        }
    }

    private sealed record StudentSettings(Uri HistoryUrl, Dictionary<Subject, Uri> Teachers);
}
