using System.Net.Sockets;
using System.Text.Json;
using Csharp;
using Lab5.Contracts;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
namespace Lab5.Student;
using System.Diagnostics;

internal static class Program
{
    private static readonly ActivitySource ActivitySource =
        new("Lab5.Student.Simulation");
    public static async Task<int> Main(string[] args)
    {
        var days = SemesterRoutes.SemesterDays;
        if (args.Length > 1 || args.Length == 1 && (!int.TryParse(args[0], out days) ||
                days is < 1 or > SemesterRoutes.SemesterDays))
        {
            Console.Error.WriteLine($"Укажите число дней от 1 до {SemesterRoutes.SemesterDays}.");
            return 1;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        var id = Guid.NewGuid();
        var day = 0;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "lab5.settings.json");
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
            
            
            using var tracerProvider = Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(
                    ResourceBuilder.CreateDefault()
                        .AddService("Lab5.Student"))
                .AddSource("Lab5.Student.Simulation")
                .AddHttpClientInstrumentation()
                .AddOtlpExporter(options =>
                {
                    options.Endpoint = new Uri("http://localhost:4317");
                })
                .Build();
            
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            var student = new HttpStudent(id, new StudentStrategy(), client, settings.HistoryUrl, settings.Teachers);

            Console.WriteLine($"Семестр: {id}");
           
            for (; day < days; day++)
            {
                using var activity = ActivitySource.StartActivity("SimulateDay");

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
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                                   or OperationCanceledException or InvalidDataException)
        {
            Console.Error.WriteLine($"Семестр {id}. День {day} не подтверждён. {ex.Message}");
            return 1;
        }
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
