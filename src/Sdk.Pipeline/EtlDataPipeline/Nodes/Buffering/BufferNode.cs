using System.Text.Json.Nodes;
using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;

/// <summary>
///     Configuration for the distribution event hub node
/// </summary>
[NodeName("BufferData", 1)]
public record BufferNodeConfiguration : PathNodeConfiguration, IChildNodeConfiguration
{
    /// <summary>
    /// </summary>
    [PropertyGroup("Timing", 0)]
    public string? BufferTime { get; set; } = "00:05:00";

    /// <summary>
    ///     An optional flag, that if set to true, will keep the data in the buffer after sending it to the distribution event
    ///     hub
    /// </summary>
    [PropertyGroup("Options", 0)]
    public bool KeepDataAfterSending { get; set; }

    /// <inheritdoc />
    public ICollection<NodeConfiguration>? Transformations { get; set; }
}

/// <summary>
///     Stores the target object in the edge buffer of its pipeline and flushes that buffer through the node's
///     transformations every <see cref="BufferNodeConfiguration.BufferTime" />.
/// </summary>
/// <remarks>
///     Buffer and flush schedule are per pipeline (AB#11771): the buffer key is tenant and pipeline id
///     (<see cref="GetBufferKey" />), so two <c>BufferData</c> pipelines on one adapter neither share an open chunk
///     nor a flush, in whatever order they are registered, updated or debug-toggled. Every run schedules (or
///     replaces) the flush of its own key; the scheduler keeps the time of the key's last flush.
/// </remarks>
[NodeConfiguration(typeof(BufferNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class BufferNode(
    NodeDelegate next,
    IEdgeDataBuffer<Dictionary<string, BsonValue>> buffer,
    IEtlContext context,
    IEtlDataOrchestrator orchestrator) : IPipelineNode
{
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<BufferNodeConfiguration>();
        var bufferKey = GetBufferKey(context);

        // we store the data in the buffer of this pipeline
        HandleLoad(dataContext, c, bufferKey);

        // (re)schedule the flush of this pipeline's buffer: replaces only this key's action and interval, so a new
        // configuration, a re-registration or a debug toggle takes effect without touching other pipelines.
        var serviceProvider = nodeContext.ServiceProvider;
        var scheduler = serviceProvider.GetRequiredService<IBufferScheduler>();
        var timeSpan = TimeSpan.TryParse(c.BufferTime, out var ts) ? ts : TimeSpan.FromSeconds(10);
        var pipelineDebugger = nodeContext.PipelineDebugger;
        var flushContext = context;

        scheduler.ScheduleOrReplace(bufferKey, async () =>
        {
            ClaimLegacyChunksIfOwner(serviceProvider, flushContext, bufferKey);

            // the user does not have to specify the buffer retrieval node
            var updatedTransforms = new List<NodeConfiguration>
            {
                new BufferRetrievalNodeConfiguration
                {
                    KeepDataAfterSending = c.KeepDataAfterSending,
                    BufferKey = bufferKey
                }
            };

            updatedTransforms.AddRange(c.Transformations ?? []);

            //this is the pipeline that loads the data and sends it to the buffer
            await orchestrator.ExecutePipelineAsync(
                new NodeDefinitionRoot { Transformations = updatedTransforms },
                flushContext, pipelineDebugger, new JsonObject());
        }, timeSpan);

        await next(dataContext, nodeContext);
    }

    /// <summary>
    ///     The buffer key of a pipeline: tenant and pipeline entity id. Stable across re-registrations, configuration
    ///     updates and debug toggles of the pipeline.
    /// </summary>
    internal static string GetBufferKey(IEtlContext etlContext)
    {
        return $"{etlContext.TenantId}/{etlContext.PipelineRtEntityId}";
    }

    /// <summary>
    ///     How long the pipeline registrations must stay unchanged before key-less chunks may be claimed: a flush right
    ///     after a (re-)registration may see only part of the adapter's pipelines (AB#11771).
    /// </summary>
    internal static TimeSpan LegacyClaimSettlePeriod { get; set; } = TimeSpan.FromMinutes(2);

    private void ClaimLegacyChunksIfOwner(IServiceProvider serviceProvider, IEtlContext etlContext, string bufferKey)
    {
        var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<BufferNode>() ??
                     NullLogger<BufferNode>.Instance;
        var registry = serviceProvider.GetService<IPipelineRegistryService>() as PipelineRegistryService;

        IReadOnlyCollection<PipelineRegistration>? registrations = null;
        string? notSettledReason = null;
        if (registry != null &&
            registry.TryGetSettledPipelineRegistrations(LegacyClaimSettlePeriod, out var settled, out notSettledReason))
        {
            registrations = settled;
            LegacyBufferChunkClaim.ReportOrphanedChunks(buffer, settled, logger);
        }

        if (buffer.CountLegacyChunks() == 0)
        {
            return;
        }

        LegacyBufferChunkClaim.TryClaim(buffer, bufferKey, etlContext, registrations, logger, notSettledReason);
    }

    private void HandleLoad(IDataContext dataContext, BufferNodeConfiguration c, string bufferKey)
    {
        var node = dataContext.Get<JsonNode>(c.Path);
        var data = LiteDbBsonConverter.ToDictionary(node);

        buffer.AddDataPoint(bufferKey, DataPoint<Dictionary<string, BsonValue>>.CreateNew(data));

        // we have consumed the data create an empty data context for the next node;
        dataContext.Set("$", new JsonObject());
    }
}
