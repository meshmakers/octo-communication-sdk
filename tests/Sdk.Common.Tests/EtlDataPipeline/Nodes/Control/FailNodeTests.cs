using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Control;

public class FailNodeTests(NodeFixture fixture) : IClassFixture<NodeFixture>
{
    private const string FakeSecret = "fake-revealed-password-42";

    private (DataContextImpl DataContext, INodeContext NodeContext) Prepare(FailNodeConfiguration configuration,
        JsonObject document)
    {
        var dataContext = new DataContextImpl(JsonDocument.Parse(document.ToJsonString()));
        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(),
            A.Fake<IPipelineLogger>(), dataContext);
        var failNodeContext = rootNodeContext.RegisterChildNode("Fail@1", 0, configuration, dataContext);
        return (dataContext, failNodeContext);
    }

    [Fact]
    public async Task Message_FailsWithTheMessage_AndDoesNotCallNext()
    {
        var next = A.Fake<NodeDelegate>();
        var (dataContext, nodeContext) = Prepare(new FailNodeConfiguration { Message = "no gap requests sent" },
            new JsonObject());

        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(next).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Equal("no gap requests sent", failure.Message);
        Assert.Null(failure.Code);
        Assert.Equal(nodeContext.NodePath.ToString(), failure.NodePath);
        A.CallTo(next).MustNotHaveHappened();
    }

    [Fact]
    public async Task Code_IsPrefixedToTheMessage()
    {
        var (dataContext, nodeContext) = Prepare(
            new FailNodeConfiguration { Message = "no gap requests sent", Code = "GAP_SEND_FAILED" },
            new JsonObject());

        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Equal("GAP_SEND_FAILED: no gap requests sent", failure.Message);
        Assert.Equal("GAP_SEND_FAILED", failure.Code);
    }

    [Fact]
    public async Task MessagePath_TakesAStringFromTheDataContext()
    {
        var (dataContext, nodeContext) = Prepare(new FailNodeConfiguration { MessagePath = "$.reason" },
            new JsonObject { ["reason"] = "3 of 5 requests failed" });

        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Equal("3 of 5 requests failed", failure.Message);
    }

    [Fact]
    public async Task MessagePath_WritesANonStringValueAsJson()
    {
        var (dataContext, nodeContext) = Prepare(new FailNodeConfiguration { MessagePath = "$.reason" },
            new JsonObject { ["reason"] = new JsonObject { ["failed"] = 3 } });

        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Equal("{\"failed\":3}", failure.Message);
    }

    [Fact]
    public async Task MessagePath_Missing_StillFailsAndNamesThePath()
    {
        var (dataContext, nodeContext) = Prepare(new FailNodeConfiguration { MessagePath = "$.reason" },
            new JsonObject());

        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Equal("No message found at path '$.reason'", failure.Message);
    }

    [Fact]
    public async Task MessageAndCode_RedactValuesRegisteredAsSecret()
    {
        var (dataContext, nodeContext) = Prepare(
            new FailNodeConfiguration
            {
                Message = $"login with {FakeSecret} refused",
                Code = $"AUTH_{FakeSecret}"
            },
            new JsonObject());
        nodeContext.RegisterSecret(FakeSecret);

        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext));

        Assert.DoesNotContain(FakeSecret, failure.Message);
        Assert.DoesNotContain(FakeSecret, failure.Code!);
        Assert.Contains("login with ", failure.Message);
        Assert.StartsWith("AUTH_", failure.Code);
    }

    [Fact]
    public async Task MessagePath_RedactsValuesRegisteredAsSecret()
    {
        var (dataContext, nodeContext) = Prepare(new FailNodeConfiguration { MessagePath = "$.reason" },
            new JsonObject { ["reason"] = $"login with {FakeSecret} refused" });
        nodeContext.RegisterSecret(FakeSecret);

        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext));

        Assert.DoesNotContain(FakeSecret, failure.Message);
        Assert.StartsWith("login with ", failure.Message);
    }

    [Fact]
    public async Task MessagePath_RedactsASecretInsideAnObjectBeforeItIsWrittenAsJson()
    {
        const string secretWithJsonEscapedCharacters = "fake+key&value<42>";
        var (dataContext, nodeContext) = Prepare(new FailNodeConfiguration { MessagePath = "$.request" },
            new JsonObject { ["request"] = new JsonObject { ["apiKey"] = secretWithJsonEscapedCharacters } });
        nodeContext.RegisterSecret(secretWithJsonEscapedCharacters);

        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext));

        Assert.DoesNotContain("fake", failure.Message);
        Assert.Contains("apiKey", failure.Message);
    }

    [Fact]
    public async Task MessagePath_RedactsASecretUsedAsAPropertyNameWithJsonEscapedCharacters()
    {
        const string secretWithJsonEscapedCharacters = "fake+key&value<42>";
        var (dataContext, nodeContext) = Prepare(new FailNodeConfiguration { MessagePath = "$.request" },
            new JsonObject { ["request"] = new JsonObject { [secretWithJsonEscapedCharacters] = "set" } });
        nodeContext.RegisterSecret(secretWithJsonEscapedCharacters);

        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext));

        Assert.DoesNotContain("fake", failure.Message);
        Assert.Contains("set", failure.Message);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task MessageAndMessagePath_BothOrNeither_IsAConfigurationError(bool setMessage, bool setMessagePath)
    {
        var configuration = new FailNodeConfiguration
        {
            Message = setMessage ? "m" : null,
            MessagePath = setMessagePath ? "$.reason" : null
        };
        var next = A.Fake<NodeDelegate>();
        var (dataContext, nodeContext) = Prepare(configuration, new JsonObject { ["reason"] = "r" });

        var error = await Assert.ThrowsAsync<PipelineExecutionException>(
            () => new FailNode(next).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains(nodeContext.NodePath.ToString(), error.Message);
        Assert.Contains("Message", error.Message);
        A.CallTo(next).MustNotHaveHappened();
    }

    [Fact]
    public async Task ConditionPath_True_Fails()
    {
        var next = A.Fake<NodeDelegate>();
        var (dataContext, nodeContext) = Prepare(
            new FailNodeConfiguration { Message = "m", ConditionPath = "$.sendFailed" },
            new JsonObject { ["sendFailed"] = true });

        await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => new FailNode(next).ProcessObjectAsync(dataContext, nodeContext));

        A.CallTo(next).MustNotHaveHappened();
    }

    public static TheoryData<string> ContinuingConditions => new()
    {
        "{\"sendFailed\":false}",
        "{\"sendFailed\":null}",
        "{}"
    };

    [Theory]
    [MemberData(nameof(ContinuingConditions))]
    public async Task ConditionPath_FalseNullOrMissing_ContinuesUnchanged(string documentJson)
    {
        var next = A.Fake<NodeDelegate>();
        var document = JsonNode.Parse(documentJson)!.AsObject();
        var (dataContext, nodeContext) = Prepare(
            new FailNodeConfiguration { Message = "m", ConditionPath = "$.sendFailed" }, document);
        var documentBefore = dataContext.Get<JsonNode>("$")!.ToJsonString();

        await new FailNode(next).ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(documentBefore, dataContext.Get<JsonNode>("$")!.ToJsonString());
    }

    public static TheoryData<string> NonBooleanConditions => new()
    {
        "{\"sendFailed\":\"true\"}",
        "{\"sendFailed\":1}",
        "{\"sendFailed\":{}}",
        "{\"sendFailed\":[]}"
    };

    [Theory]
    [MemberData(nameof(NonBooleanConditions))]
    public async Task ConditionPath_NotABoolean_IsAnOrdinaryErrorNamingNodeAndConditionPath(string documentJson)
    {
        var next = A.Fake<NodeDelegate>();
        var document = JsonNode.Parse(documentJson)!.AsObject();
        var (dataContext, nodeContext) = Prepare(
            new FailNodeConfiguration { Message = "m", ConditionPath = "$.sendFailed" }, document);

        var error = await Assert.ThrowsAsync<PipelineExecutionException>(
            () => new FailNode(next).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains(nodeContext.NodePath.ToString(), error.Message);
        Assert.Contains("$.sendFailed", error.Message);
        A.CallTo(next).MustNotHaveHappened();
    }
}
