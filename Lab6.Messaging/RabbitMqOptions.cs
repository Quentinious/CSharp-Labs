namespace Lab6.Messaging;

public sealed class RabbitMqOptions
{
    public string HostName { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 5672;
    public string VirtualHost { get; init; } = "/";
    public required string UserName { get; init; }
    public required string Password { get; init; }
}
