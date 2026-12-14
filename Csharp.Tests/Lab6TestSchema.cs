using Dapper;
using Npgsql;

namespace Csharp.Tests;

internal sealed class Lab6TestSchema(string area) : IAsyncDisposable
{
    public string Name { get; } = $"lab6_{area}_test_{Guid.NewGuid():N}";
    public string ConnectionString { get; } = Environment.GetEnvironmentVariable("LAB6_TEST_POSTGRES")
        ?? throw new InvalidOperationException("Задайте LAB6_TEST_POSTGRES.");

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var connection = new NpgsqlConnection(ConnectionString);
        using var identifiers = new NpgsqlCommandBuilder();
        await connection.ExecuteAsync(new CommandDefinition(
            $"DROP SCHEMA IF EXISTS {identifiers.QuoteIdentifier(Name)} CASCADE",
            cancellationToken: deadline.Token));
    }
}
