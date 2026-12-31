using Meshmakers.Octo.ConstructionKit.Contracts;

namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
///     A start met no registration of its pipeline. Nothing of the run was executed, so the start can be repeated.
/// </summary>
internal sealed class PipelineNotRegisteredException(string tenantId, RtEntityId pipelineRtEntityId)
    : PipelineExecutionException(PipelineNotFound(tenantId, pipelineRtEntityId).Message);
