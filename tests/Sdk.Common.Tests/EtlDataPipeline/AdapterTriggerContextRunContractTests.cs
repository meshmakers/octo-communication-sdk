using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Sdk.Common.Tests.EtlDataPipeline;

/// <summary>
///     The trigger context of the SDK keeps the promises of the <c>concurrency</c> setting.
/// </summary>
public class AdapterTriggerContextRunContractTests : PipelineRunContractTests
{
    private Exception? _nextFailure;

    protected override ITriggerContext CreateTriggerContext(IServiceProvider serviceProvider, string tenantId,
        OctoObjectId dataFlowRtId, RtEntityId pipelineRtEntityId, INodeContext nodeContext,
        IGlobalConfiguration globalConfiguration)
    {
        return new AdapterTriggerContext(serviceProvider, tenantId, dataFlowRtId, pipelineRtEntityId, nodeContext,
            globalConfiguration);
    }

    protected override IContextCreatorService CreateContextCreatorService()
    {
        var service = A.Fake<IContextCreatorService>();
        A.CallTo(() => service.CreateEtlContext<IEtlContext>(A<PipelineRegistration>._, A<ExecutePipelineOptions>._,
            A<Guid>._)).ReturnsLazily(() =>
        {
            if (Interlocked.Exchange(ref _nextFailure, null) is { } failure)
            {
                throw failure;
            }

            var etlContext = A.Fake<IEtlContext>();
            A.CallTo(() => etlContext.Properties).Returns(new Dictionary<string, object?>());
            return Task.FromResult(etlContext);
        });
        return service;
    }

    protected override void FailNextEtlContext(Exception exception)
    {
        _nextFailure = exception;
    }
}
