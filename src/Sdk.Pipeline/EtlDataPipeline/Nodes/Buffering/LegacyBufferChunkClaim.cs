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
/// </remarks>
internal static class LegacyBufferChunkClaim
{
    /// <summary>
    ///     Claims the key-less chunks for <paramref name="bufferKey" /> when the pipeline of
    ///     <paramref name="etlContext" /> is the only registered pipeline with a <c>BufferData</c> node.
    ///     Returns the number of chunks claimed.
    /// </summary>
    public static int TryClaim<T>(IEdgeDataBuffer<T> buffer, string bufferKey, IEtlContext etlContext,
        IEnumerable<PipelineRegistration>? registrations, ILogger logger)
    {
        var legacyChunks = buffer.CountLegacyChunks();
        if (legacyChunks == 0)
        {
            return 0;
        }

        if (registrations == null)
        {
            logger.LogWarning(
                "{LegacyChunks} edge buffer chunk(s) written before the per-pipeline buffer (AB#11771) are kept: " +
                "the adapter has no pipeline registry to tell which pipeline owns them.", legacyChunks);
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
