using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;

namespace Sdk.Common.Tests.EtlDataPipeline;

public class PipelineFailedOnPurposeExceptionTests
{
    [Fact]
    public void Constructors_AreNotPublic_SoOnlyTheSdkCreatesItWithARedactedMessage()
    {
        var publicConstructors = typeof(PipelineFailedOnPurposeException).GetConstructors();

        Assert.Empty(publicConstructors);
    }
}
