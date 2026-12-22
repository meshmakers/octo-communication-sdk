using Testcontainers.RabbitMq;

namespace Sdk.Common.IntegrationTests.Messaging;

/// <summary>A RabbitMQ broker in a container, with a look at its queues.</summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    public const string User = "guest";
    public const string Password = "guest";

    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:3-management")
        .WithUsername(User)
        .WithPassword(Password)
        .Build();

    public string Host => _container.Hostname;

    public ushort Port => _container.GetMappedPublicPort(5672);

    public async ValueTask InitializeAsync() => await _container.StartAsync();

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    /// <summary>
    ///     The queues whose name contains <paramref name="namePart" />, each with its ready and unacknowledged messages as
    ///     the broker counts them.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, (int Ready, int Unacknowledged)>> GetQueuesAsync(string namePart)
    {
        var result = await _container.ExecAsync(
            ["rabbitmqctl", "-q", "list_queues", "--no-table-headers", "name", "messages_ready", "messages_unacknowledged"]);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"rabbitmqctl failed: {result.Stderr}");
        }

        return result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('\t'))
            .Where(parts => parts.Length == 3 && parts[0].Contains(namePart, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(parts => parts[0], parts => (int.Parse(parts[1]), int.Parse(parts[2])));
    }

    /// <summary>
    ///     From now on the broker refuses messages to the queue while one is ready in it.
    /// </summary>
    public async Task RefuseMessagesAsync(string queue)
    {
        var result = await _container.ExecAsync(
        [
            "rabbitmqctl", "-q", "set_policy", "--apply-to", "queues", "refuse-" + Guid.NewGuid().ToString("N"),
            "^" + queue + "$", """{"max-length":1,"overflow":"reject-publish"}"""
        ]);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"rabbitmqctl failed: {result.Stderr}");
        }
    }
}
