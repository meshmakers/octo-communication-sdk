using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Sdk.Common.Web.Tests.HttpTriggers.HttpTriggerTestSupport;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace Sdk.Common.Web.Tests.HttpTriggers;

/// <summary>
/// The trigger node publishes its route, runs the pipeline per request, audits the registration, uses the host's
/// error mapper and dry run, and removes everything on stop.
/// </summary>
public class FromHttpRequestNode2Tests
{
    private readonly RecordingAudit _audit = new();
    private readonly HttpRouteService _routeService;
    private readonly INodeContext _nodeContext = A.Fake<INodeContext>();
    private readonly ITriggerContext _triggerContext = A.Fake<ITriggerContext>();
    private readonly IHttpTriggerDryRunEndpoints _dryRun = A.Fake<IHttpTriggerDryRunEndpoints>();
    private readonly IHttpRouteErrorMapper _errorMapper = A.Fake<IHttpRouteErrorMapper>();

    public FromHttpRequestNode2Tests()
    {
        _routeService = CreateService(new AllowAllCallerCheck(), _audit);
        A.CallTo(() => _triggerContext.TenantId).Returns(TenantId);
        A.CallTo(() => _triggerContext.NodeContext).Returns(_nodeContext);
        A.CallTo(() => _nodeContext.GetNodeConfiguration<FromHttpRequestNodeConfiguration2>())
            .Returns(new FromHttpRequestNodeConfiguration2 { Path = "/webhook", Method = HttpMethod.Post });
        A.CallTo(() => _errorMapper.TryMap(A<Exception>._)).Returns(null);
    }

    private FromHttpRequestNode2 CreateNode() =>
        new(NullLogger<FromHttpRequestNode2>.Instance, _routeService, _audit, _errorMapper, _dryRun);

    private static DefaultHttpContext Webhook(string? jsonBody = null) =>
        Request("POST", $"/{TenantId}/webhook", jsonBody, jsonBody == null ? null : "application/json");

    [Fact]
    public async Task Start_PublishesTheRoute_RunsThePipeline_AndAuditsTheRegistration()
    {
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .Returns(Task.FromResult<object?>(new JsonObject { ["answer"] = 42 }));
        var node = CreateNode();

        await node.StartAsync(_triggerContext);
        var context = Webhook("{\"a\":1}");

        Assert.True(await _routeService.SendRequestAsync(context));
        Assert.Equal("{\"answer\":42}", await ReadBodyAsync(context));
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._,
                A<object?>.That.Matches(i => ((JsonNode)i!)["body"]!["a"]!.GetValue<int>() == 1)))
            .MustHaveHappenedOnceExactly();
        var registered = Assert.Single(_audit.Registered);
        Assert.Equal((TenantId, "/webhook"), (registered.TenantId, registered.Route.Route));
        A.CallTo(() => _dryRun.Register(_triggerContext, A<FromHttpRequestNodeConfiguration2>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Stop_RemovesTheRoute_AndDisposesTheDryRunEndpoint()
    {
        var endpoint = A.Fake<IAsyncDisposable>();
        A.CallTo(() => _dryRun.Register(A<ITriggerContext>._, A<FromHttpRequestNodeConfiguration2>._))
            .Returns(endpoint);
        var node = CreateNode();
        await node.StartAsync(_triggerContext);

        await node.StopAsync(_triggerContext);

        Assert.False(await _routeService.SendRequestAsync(Webhook()));
        A.CallTo(() => endpoint.DisposeAsync()).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task HostException_MappedByTheErrorMapper_IsTheAnswer()
    {
        var hostError = new InvalidOperationException("host specific");
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .ThrowsAsync(hostError);
        A.CallTo(() => _errorMapper.TryMap(hostError)).Returns(new JsonObject { ["mapped"] = true });
        await CreateNode().StartAsync(_triggerContext);
        var context = Webhook();

        await _routeService.SendRequestAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("{\"mapped\":true}", await ReadBodyAsync(context));
    }

    [Fact]
    public async Task UnmappedException_GetsTheGenericErrorBody()
    {
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .ThrowsAsync(new PipelineExecutionException("node failed"));
        await CreateNode().StartAsync(_triggerContext);
        var context = Webhook();

        await _routeService.SendRequestAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("{\"errorMessage\":\"node failed\"}", await ReadBodyAsync(context));
    }

    [Fact]
    public async Task ConcurrencySetting_ARunIsActive_AnswersConflictWithTheActiveRunAndRunsNothing()
    {
        await using var host = await WaitingHttpHost.StartAsync(Definition("Reject"));
        var first = host.CallAsync();
        await host.UntilRunsAsync(1);

        var (status, body) = await host.CallAsync();

        Assert.Equal(StatusCodes.Status409Conflict, status);
        Assert.Equal(PipelineRunRefusedException.ActiveErrorCode, body["errorCode"]!.GetValue<string>());
        Assert.Equal(host.Runs[0].ExecutionId.ToString(), body["activeExecutionId"]!.GetValue<string>());
        Assert.StartsWith(PipelineRunRefusedException.ActiveErrorCode + ": ", body["errorMessage"]!.GetValue<string>());
        Assert.Single(host.Runs);
        host.Runs[0].End.SetResult();
        Assert.Equal(StatusCodes.Status200OK, (await first).Status);
    }

    [Fact]
    public async Task WithoutTheConcurrencySetting_RequestsRunInParallel()
    {
        await using var host = await WaitingHttpHost.StartAsync(Definition(null));
        var calls = new[] { host.CallAsync(), host.CallAsync() };

        await host.UntilRunsAsync(2);

        host.Runs.ForEach(r => r.End.SetResult());
        Assert.All(await Task.WhenAll(calls), c => Assert.Equal(StatusCodes.Status200OK, c.Status));
    }

    [Fact]
    public async Task CallWaits_PipelineIsDeployedAgain_RunsWithTheNewDefinitionAfterTheOldRun()
    {
        await using var host = await WaitingHttpHost.StartAsync(Definition("Wait"));
        var active = host.CallAsync();
        await host.UntilRunsAsync(1);
        var waiting = host.CallAsync();
        await Task.Delay(300, TestContext.Current.CancellationToken);

        await host.DeployAsync(Definition("Wait"));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Single(host.Runs);

        host.Runs[0].End.SetResult();
        await host.UntilRunsAsync(2);
        Assert.Equal((1, 2), (host.Runs[0].Revision, host.Runs[1].Revision));
        host.Runs[1].End.SetResult();
        Assert.Equal(StatusCodes.Status200OK, (await waiting).Status);
        await active;
    }

    [Theory]
    [InlineData("path: /other")]
    [InlineData("path: /webhook\n    requiredRoles: [Billing]")]
    [InlineData("path: /webhook\n    allowAnonymous: true")]
    public async Task CallWaits_RouteOrItsAccessChanges_IsAnsweredAndDoesNotRun(string route)
    {
        await using var host = await WaitingHttpHost.StartAsync(Definition("Wait"));
        var active = host.CallAsync();
        await host.UntilRunsAsync(1);
        var waiting = host.CallAsync();
        await Task.Delay(300, TestContext.Current.CancellationToken);

        await host.DeployAsync(Definition("Wait", route));

        var (status, body) = await waiting;
        Assert.Equal(StatusCodes.Status409Conflict, status);
        Assert.Equal(PipelineRunRefusedException.TriggerGoneErrorCode, body["errorCode"]!.GetValue<string>());
        host.Runs[0].End.SetResult();
        await active;
        Assert.Single(host.Runs);
    }

    [Fact]
    public async Task CallWaits_CallerGoesAway_LeavesTheLine()
    {
        await using var host = await WaitingHttpHost.StartAsync(Definition("Wait"));
        var active = host.CallAsync();
        await host.UntilRunsAsync(1);
        using var gone = new CancellationTokenSource();
        var waiting = host.CallAsAsync(gone);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        await gone.CancelAsync();

        await waiting.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        host.Runs[0].End.SetResult();
        await active;
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Single(host.Runs);
    }

    private static string Definition(string? whenBusy, string route = "path: /webhook")
    {
        return $"""
                triggers:
                  - type: FromHttpRequest@2
                    method: Post
                    {route}
                    {(whenBusy == null ? "" : $"concurrency: {{ whenBusy: {whenBusy} }}")}
                transformations: []
                """;
    }

    [Fact]
    public void AddHttpRequestTrigger_RegistersTheEdgeDefaults()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<AdapterOptions>(_ => { });
        var builder = A.Fake<IDataPipelineBuilder>();
        A.CallTo(() => builder.Services).Returns(services);

        builder.AddHttpRequestTrigger();
        using var provider = services.BuildServiceProvider();

        Assert.IsType<SiteTokenCallerCheck>(provider.GetRequiredService<IHttpRouteCallerCheck>());
        Assert.IsType<LogOnlyHttpRouteAudit>(provider.GetRequiredService<IHttpRouteAudit>());
        Assert.IsType<NoHttpTriggerDryRunEndpoints>(provider.GetRequiredService<IHttpTriggerDryRunEndpoints>());
        Assert.IsType<NoHttpRouteErrorMapper>(provider.GetRequiredService<IHttpRouteErrorMapper>());
        Assert.IsType<HttpRouteService>(provider.GetRequiredService<IHttpRouteService>());
        A.CallTo(() => builder.RegisterTriggerNode<FromHttpRequestNode2>()).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task AddHttpRequestTrigger_KeepsTheHostsOwnRegistrations()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<AdapterOptions>(_ => { });
        var hostCheck = new AllowAllCallerCheck();
        var hostAudit = new RecordingAudit();
        services.AddSingleton<IHttpRouteCallerCheck>(hostCheck);
        services.AddSingleton<IHttpRouteAudit>(hostAudit);
        var builder = A.Fake<IDataPipelineBuilder>();
        A.CallTo(() => builder.Services).Returns(services);

        builder.AddHttpRequestTrigger();
        await using var provider = services.BuildServiceProvider();

        Assert.Same(hostCheck, provider.GetRequiredService<IHttpRouteCallerCheck>());
        Assert.Same(hostAudit, provider.GetRequiredService<IHttpRouteAudit>());
    }

    private static ServiceProvider EdgeDefaults(Dictionary<string, string?> configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(configuration).Build());
        services.Configure<AdapterOptions>(o => o.DedicatedTenantId = TenantId);
        var builder = A.Fake<IDataPipelineBuilder>();
        A.CallTo(() => builder.Services).Returns(services);
        builder.AddHttpRequestTrigger();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task EdgeDefaults_ReadTheSiteTokenAndOriginsFromTheirSection()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await using var provider = EdgeDefaults(new Dictionary<string, string?>
        {
            ["Adapter:HttpTrigger:SiteToken"] = token,
            ["Adapter:HttpTrigger:AllowedOrigins:0"] = "http://localhost:5173"
        });
        var routes = provider.GetRequiredService<IHttpRouteService>();
        routes.CreateRoute(Route("/webhook", HttpMethod.Post, _ => Task.FromResult<JsonNode?>(new JsonObject())));

        var context = Webhook();
        context.Request.Headers[SiteTokenCallerCheck.SiteTokenHeader] = token;
        context.Request.Headers.Origin = "http://localhost:5173";

        Assert.True(await routes.SendRequestAsync(context));
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("http://localhost:5173", context.Response.Headers.AccessControlAllowOrigin.ToString());
    }

    [Fact]
    public async Task EdgeDefaults_RouteWithRequiredRoles_ThePipelineDoesNotStart()
    {
        await using var provider = EdgeDefaults(new Dictionary<string, string?>
        {
            ["Adapter:HttpTrigger:SiteToken"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        });
        var routes = provider.GetRequiredService<IHttpRouteService>();
        var audit = new RecordingAudit();
        A.CallTo(() => _nodeContext.GetNodeConfiguration<FromHttpRequestNodeConfiguration2>())
            .Returns(new FromHttpRequestNodeConfiguration2
            {
                Path = "/webhook", Method = HttpMethod.Post, AllowAnonymous = false, RequiredRoles = ["Clerk"]
            });
        var node = new FromHttpRequestNode2(NullLogger<FromHttpRequestNode2>.Instance, routes, audit, _errorMapper,
            _dryRun);

        await Assert.ThrowsAsync<HttpRouteException>(() => node.StartAsync(_triggerContext));

        Assert.False(await routes.SendRequestAsync(Webhook()));
        Assert.Empty(audit.Registered);
        A.CallTo(() => _dryRun.Register(A<ITriggerContext>._, A<FromHttpRequestNodeConfiguration2>._))
            .MustNotHaveHappened();
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task EdgeDefaults_WithoutASiteToken_RefuseTheRoute()
    {
        // The whole default composition: nothing configured, so every call is refused.
        await using var provider = EdgeDefaults(new Dictionary<string, string?>());
        var routes = provider.GetRequiredService<IHttpRouteService>();
        routes.CreateRoute(Route("/webhook", HttpMethod.Post, _ => Task.FromResult<JsonNode?>(new JsonObject())));

        var context = Webhook();
        context.Request.Headers[SiteTokenCallerCheck.SiteTokenHeader] =
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        Assert.True(await routes.SendRequestAsync(context));
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }
}
