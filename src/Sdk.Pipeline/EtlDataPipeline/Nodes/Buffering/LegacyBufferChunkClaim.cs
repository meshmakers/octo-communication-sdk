using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;

/// <summary>
///     Hands the buffer chunks written before AB#11771 (no buffer key) to their pipeline after an upgrade.
/// </summary>
/// <remarks>
///     Before AB#11771 all <c>BufferData</c> pipelines of an adapter wrote into one shared buffer, so a key-less
///     chunk can only be attributed safely when the adapter runs exactly one <c>BufferData</c> pipeline: then that
///     pipeline claims them on its next flush and sends them through its own transformations. With several
///     <c>BufferData</c> pipelines (or without a pipeline registry) the chunks stay on disk untouched and every
///     flush logs a warning; nothing is sent through a pipeline that may not own the data, and nothing is deleted.
///     The decision needs a settled registry (no registration batch running, no failed registration, no change for
///     a settle period, see <see cref="PipelineRegistryService.TryGetSettledPipelineRegistrations" />): a snapshot
///     taken while the pipelines are registered one by one may show one <c>BufferData</c> pipeline where there are
///     two. A claim is also refused for good while the buffer holds chunks of another buffer key - stored proof that
///     another <c>BufferData</c> pipeline ran on this adapter.
/// </remarks>
internal static class LegacyBufferChunkClaim
{
    /// <summary>
    ///     Claims the key-less chunks for <paramref name="bufferKey" /> when the pipeline of
    ///     <paramref name="etlContext" /> is the only registered pipeline with a <c>BufferData</c> node.
    ///     Returns the number of chunks claimed.
    /// </summary>
    /// <param name="buffer">The edge buffer of the adapter.</param>
    /// <param name="bufferKey">The buffer key of the flushing pipeline.</param>
    /// <param name="etlContext">The context of the flushing pipeline.</param>
    /// <param name="registrations">
    ///     A settled snapshot of the adapter's pipeline registrations, or <c>null</c> when none is available
    ///     (<paramref name="unavailableReason" /> says why).
    /// </param>
    /// <param name="logger">Logger for the warnings.</param>
    /// <param name="unavailableReason">Why <paramref name="registrations" /> is <c>null</c>.</param>
    public static int TryClaim<T>(IEdgeDataBuffer<T> buffer, string bufferKey, IEtlContext etlContext,
        IEnumerable<PipelineRegistration>? registrations, ILogger logger, string? unavailableReason = null)
    {
        var legacyChunks = buffer.CountLegacyChunks();
        if (legacyChunks == 0)
        {
            return 0;
        }

        if (registrations == null)
        {
            logger.LogWarning(
                "{LegacyChunks} edge buffer chunk(s) written before the per-pipeline buffer (AB#11771) are kept for " +
                "now: their owner cannot be determined ({Reason}).", legacyChunks,
                unavailableReason ?? "the adapter has no pipeline registry");
            return 0;
        }

        var bufferedPipelines = registrations
            .Where(r => ContainsBufferNode(r.NodeDefinitionRoot))
            .Select(r => (TenantId: r.TenantId.ToLowerInvariant(), r.PipelineRtEntityId))
            .Distinct()
            .ToList();

        if (bufferedPipelines.Count == 1 &&
            string.Equals(bufferedPipelines[0].TenantId, etlContext.TenantId, StringComparison.OrdinalIgnoreCase) &&
            bufferedPipelines[0].PipelineRtEntityId == etlContext.PipelineRtEntityId)
        {
            var otherKeys = buffer.CountChunksByKey().Keys
                .Where(k => !string.Equals(k, bufferKey, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (otherKeys.Count > 0)
            {
                logger.LogWarning(
                    "{LegacyChunks} edge buffer chunk(s) written before the per-pipeline buffer (AB#11771) are kept: " +
                    "the buffer also holds chunks of {OtherBuffers}, so another BufferData pipeline ran on this " +
                    "adapter and may own them.", legacyChunks, string.Join(", ", otherKeys));
                return 0;
            }

            var claimed = buffer.ClaimLegacyChunks(bufferKey);
            logger.LogWarning(
                "Claimed {Claimed} edge buffer chunk(s) written before the per-pipeline buffer (AB#11771) for " +
                "'{BufferKey}', the only BufferData pipeline of this adapter; they are flushed with its buffer.",
                claimed, bufferKey);
            return claimed;
        }

        logger.LogWarning(
            "{LegacyChunks} edge buffer chunk(s) written before the per-pipeline buffer (AB#11771) are kept: " +
            "{BufferedPipelines} BufferData pipelines are registered on this adapter, so their owner is unknown. " +
            "They are flushed by the next BufferData pipeline that runs as the only one on the adapter.",
            legacyChunks, bufferedPipelines.Count);
        return 0;
    }

    /// <summary>
    ///     Logs a warning for chunks whose buffer key belongs to no registered <c>BufferData</c> pipeline - a pipeline
    ///     that was deleted, re-created with another id or deployed without its <c>BufferData</c> node. Nobody flushes
    ///     these chunks after an adapter restart; they stay on disk until the pipeline runs again. Returns the number
    ///     of such chunks.
    /// </summary>
    public static int ReportOrphanedChunks<T>(IEdgeDataBuffer<T> buffer,
        IEnumerable<PipelineRegistration> registrations, ILogger logger)
    {
        var bufferedKeys = registrations
            .Where(r => ContainsBufferNode(r.NodeDefinitionRoot))
            .Select(r => $"{r.TenantId}/{r.PipelineRtEntityId}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var orphaned = buffer.CountChunksByKey()
            .Where(x => !bufferedKeys.Contains(x.Key))
            .ToList();
        if (orphaned.Count == 0)
        {
            return 0;
        }

        var count = orphaned.Sum(x => x.Value);
        logger.LogWarning(
            "{OrphanedChunks} edge buffer chunk(s) belong to no registered BufferData pipeline ({OrphanedBuffers}) " +
            "and are not sent: deploy that pipeline (with its BufferData node) again to flush them.",
            count, string.Join(", ", orphaned.Select(x => $"{x.Key}: {x.Value}")));
        return count;
    }

    /// <summary>
    ///     True when the definition holds a <c>BufferData</c> node at any depth (child transformations, switch cases).
    /// </summary>
    internal static bool ContainsBufferNode(NodeDefinitionRoot? nodeDefinitionRoot)
    {
        return nodeDefinitionRoot != null && ContainsBufferNode(nodeDefinitionRoot.Transformations);
    }

    private static bool ContainsBufferNode(ICollection<NodeConfiguration>? transformations)
    {
        if (transformations == null)
        {
            return false;
        }

        foreach (var nodeConfiguration in transformations)
        {
            if (nodeConfiguration is BufferNodeConfiguration)
            {
                return true;
            }

            if (nodeConfiguration is IChildNodeConfiguration child && ContainsBufferNode(child.Transformations))
            {
                return true;
            }

            if (nodeConfiguration is SwitchNodeConfiguration switchNode &&
                (switchNode.Cases.Any(x => ContainsBufferNode(x.Transformations)) ||
                 ContainsBufferNode(switchNode.Default)))
            {
                return true;
            }
        }

        return false;
    }
}
