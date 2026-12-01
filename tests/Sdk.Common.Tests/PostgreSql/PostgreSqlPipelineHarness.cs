using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.PostgreSqlNodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sdk.Common.Tests.PostgreSql;

/// <summary>
/// Runs pipeline YAML with <c>PostgreSqlWrite@1</c> through the real serializer, node registration, orchestrator and
/// pipeline logger, and keeps everything an execution leaves behind.
/// </summary>
internal sealed class PostgreSqlPipelineHarness : IDisposable
{
    public const string ServerName = "target-db";

    private readonly ServiceProvider _provider;
    private readonly JsonObject _configuration;
    private readonly CapturingLoggerProvider _logs = new();

    public PostgreSqlPipelineHarness(JsonObject configuration, Action<IServiceCollection>? configure = null)
    {
        _configuration = configuration;
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(_logs);
        });
        services.AddDataPipeline().AddPostgreSqlNodes();
        configure?.Invoke(services);
        _provider = services.BuildServiceProvider();
    }

    public IServiceProvider Services => _provider;

    /// <summary>Everything logged so far, of every category and level, exceptions included.</summary>
    public string Logs => string.Join('\n', _logs.Lines);

    public async Task<Outcome> RunAsync(string yaml, JsonNode? data, bool dryRun = false)
    {
        return await RunAsync(await _provider.GetRequiredService<IPipelineConfigurationSerializer>()
            .DeserializeAsync(yaml), data, dryRun);
    }

    public async Task<Outcome> RunAsync(NodeDefinitionRoot definition, JsonNode? data, bool dryRun = false)
    {
        var context = new DefaultEtlContext("tenant", OctoObjectId.GenerateNewId(), Guid.NewGuid(),
            new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId()), DateTime.UtcNow, null,
            new GlobalConfiguration([
                new ConfigurationDto(OctoObjectId.GenerateNewId(),
                    new RtCkId<CkTypeId>("System.Communication/PostgreSqlConfiguration"), ServerName,
                    _configuration.ToJsonString())
            ]),
            new Dictionary<string, object?>());
        var debugger = dryRun
            ? new DefaultPipelineDebugger(_provider.GetRequiredService<ILoggerFactory>())
            : null;
        debugger?.RegisterPipelineRtEntityId(context.PipelineRtEntityId, context.PipelineExecutionId);
        var orchestrator = new EtlDataOrchestrator(_provider, _provider.GetRequiredService<INodeLookupService>());

        object? result = null;
        Exception? failure = null;
        try
        {
            result = await orchestrator.ExecutePipelineAsync<IEtlContext>(definition, context, debugger, data,
                new DefaultPipelineExecutionMode { IsDryRun = dryRun });
        }
        catch (Exception e)
        {
            failure = e;
        }

        var points = debugger?.GetDebugInformation().DebugPoints.ToList() ?? [];
        var intent = points.Select(point => point.DryRunIntent).SingleOrDefault(text => text != null);
        var debugText = string.Join('\n', points.Select(point =>
            $"{point.Input}\n{point.Output}\n{point.DryRunIntent}\n" +
            string.Join('\n', point.Messages?.Select(message => message.ToString()) ?? [])));
        return new Outcome(failure, (result as JsonNode)?.ToJsonString(), intent, debugText);
    }

    public void Dispose() => _provider.Dispose();

    /// <summary>What one execution left behind.</summary>
    /// <param name="Failure">The exception, null when the execution succeeded</param>
    /// <param name="Result">The execution result as JSON</param>
    /// <param name="Intent">The dry-run intent as JSON</param>
    /// <param name="DebugText">Debug snapshots and messages</param>
    internal sealed record Outcome(Exception? Failure, string? Result, string? Intent, string DebugText)
    {
        /// <summary>Message, stack trace and every inner exception.</summary>
        public string FailureText => Failure?.ToString() ?? string.Empty;
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Lines);

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lines.Enqueue($"{logLevel} {category} {formatter(state, exception)} {exception}");
        }
    }
}
