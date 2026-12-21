using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Microsoft.AspNetCore.Http;
using static Sdk.Common.Web.Tests.HttpTriggers.HttpTriggerTestSupport;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace Sdk.Common.Web.Tests.HttpTriggers;

/// <summary>
/// The route table of the HTTP trigger: route matching under the tenant prefix, request data, error body and
/// response guard, the audit of every answered request and the thread safety of the table.
/// </summary>
public class HttpRouteServiceTests
{
    private readonly RecordingAudit _audit = new();
    private readonly HttpRouteService _service;

    public HttpRouteServiceTests()
    {
        _service = CreateService(new AllowAllCallerCheck(), _audit);
    }

    private static Task<JsonNode?> Capture(JsonNode input, Action<JsonNode> sink)
    {
        sink(input);
        return Task.FromResult<JsonNode?>(null);
    }

    [Fact]
    public void CreateRoute_Twice_ThrowsHttpRouteException()
    {
        _service.CreateRoute(Route("/test", HttpMethod.Post, _ => Task.FromResult<JsonNode?>(null)));

        Assert.Throws<HttpRouteException>(() =>
            _service.CreateRoute(Route("/TEST", HttpMethod.Post, _ => Task.FromResult<JsonNode?>(null))));
    }

    [Fact]
    public void HandleDispose_RemovesTheRoute_SoItCanBePublishedAgain()
    {
        var handle = _service.CreateRoute(Route("/test", HttpMethod.Get, _ => Task.FromResult<JsonNode?>(null)));

        handle.Dispose();

        _service.CreateRoute(Route("/test", HttpMethod.Get, _ => Task.FromResult<JsonNode?>(null)));
    }

    [Fact]
    public void CreateRoute_RefusedByTheCallerCheck_IsNotPublished()
    {
        var service = CreateService(new RefusingCallerCheck());

        Assert.Throws<HttpRouteException>(() =>
            service.CreateRoute(Route("/test", HttpMethod.Get, _ => Task.FromResult<JsonNode?>(null))));
        // Not in the table: a check that accepts it later can publish it.
        _service.CreateRoute(Route("/test", HttpMethod.Get, _ => Task.FromResult<JsonNode?>(null)));
    }

    [Fact]
    public async Task KnownRoute_UnderTheTenantPrefix_CaseInsensitive_RunsThePipeline()
    {
        JsonNode? received = null;
        _service.CreateRoute(Route("/Api/Data", HttpMethod.Get, i => Capture(i, n => received = n)));

        var context = Request("get", $"/{TenantId.ToUpperInvariant()}/api/DATA");

        Assert.True(await _service.SendRequestAsync(context));
        Assert.Equal($"/{TenantId.ToLowerInvariant()}/api/data", received!["path"]!.GetValue<string>());
        Assert.Equal("GET", received["method"]!.GetValue<string>());
    }

    [Fact]
    public async Task PathWithoutTheTenantPrefix_IsNotARoute()
    {
        _service.CreateRoute(Route("/api/data", HttpMethod.Get, _ => Task.FromResult<JsonNode?>(null)));

        Assert.False(await _service.SendRequestAsync(Request("GET", "/api/data")));
        Assert.False(await _service.SendRequestAsync(Request("GET", $"/{TenantId}/unknown")));
        Assert.Empty(_audit.Completed);
    }

    [Fact]
    public async Task KnownPathWithAnotherMethod_KeepsTheEmpty200()
    {
        var executed = false;
        _service.CreateRoute(Route("/api/data", HttpMethod.Post, _ =>
        {
            executed = true;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }));

        var context = Request("GET", $"/{TenantId}/api/data");

        Assert.True(await _service.SendRequestAsync(context));
        Assert.False(executed);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Body.Length);
    }

    [Fact]
    public async Task JsonBody_IsParsed_TextBody_StaysText_QueryIsCopied()
    {
        JsonNode? json = null;
        JsonNode? text = null;
        _service.CreateRoute(Route("/json", HttpMethod.Post, i => Capture(i, n => json = n)));
        _service.CreateRoute(Route("/text", HttpMethod.Post, i => Capture(i, n => text = n)));

        var jsonContext = Request("POST", $"/{TenantId}/json", "{\"name\":\"a\",\"value\":42}", "application/json");
        jsonContext.Request.QueryString = new QueryString("?foo=bar&empty=&many=1&many=2");
        await _service.SendRequestAsync(jsonContext);
        await _service.SendRequestAsync(Request("POST", $"/{TenantId}/text", "Hello", "text/plain"));

        Assert.Equal(42, json!["body"]!["value"]!.GetValue<int>());
        Assert.Equal("bar", json["query"]!["foo"]!.GetValue<string>());
        Assert.Null(json["query"]!["empty"]);
        Assert.Equal(2, json["query"]!["many"]!.AsArray().Count);
        Assert.Equal("Hello", text!["body"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, "application/json; charset=utf-8", false)]
    [InlineData(true, "application/json; charset=utf-8", true)]
    [InlineData(true, "application/problem+json", true)]
    public async Task JsonMediaTypes_AreParsedOnlyWhenTheRouteAsksForIt(bool parses, string contentType,
        bool parsedAsJson)
    {
        JsonNode? received = null;
        _service.CreateRoute(Route("/media", HttpMethod.Post, i => Capture(i, n => received = n),
            parsesJsonMediaTypes: parses));

        await _service.SendRequestAsync(Request("POST", $"/{TenantId}/media", "{\"a\":1}", contentType));

        Assert.Equal(parsedAsJson, received!["body"] is JsonObject);
    }

    [Fact]
    public async Task BinaryBody_ArrivesAsBase64()
    {
        JsonNode? received = null;
        _service.CreateRoute(Route("/bin", HttpMethod.Post, i => Capture(i, n => received = n)));
        var bytes = new byte[] { 0, 1, 2, 255 };
        var context = Request("POST", $"/{TenantId}/bin");
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = "application/octet-stream";

        await _service.SendRequestAsync(context);

        Assert.Equal(Convert.ToBase64String(bytes), received!["body"]!.GetValue<string>());
        Assert.Equal("base64", received["bodyEncoding"]!.GetValue<string>());
    }

    [Fact]
    public async Task CredentialHeaders_AreWithheld_UnlessTheRouteReceivesThem()
    {
        JsonNode? plain = null;
        JsonNode? receiving = null;
        _service.CreateRoute(Route("/plain", HttpMethod.Post, i => Capture(i, n => plain = n)));
        _service.CreateRoute(Route("/receiving", HttpMethod.Post, i => Capture(i, n => receiving = n),
            receivesCredentialHeaders: true));

        foreach (var path in new[] { "/plain", "/receiving" })
        {
            var context = Request("POST", $"/{TenantId}{path}");
            context.Request.Headers.Authorization = "Bearer x";
            context.Request.Headers.Cookie = "c=1";
            context.Request.Headers["X-Other"] = "kept";
            await _service.SendRequestAsync(context);
        }

        Assert.Null(plain!["headers"]!["Authorization"]);
        Assert.Null(plain["headers"]!["Cookie"]);
        Assert.Equal("kept", plain["headers"]!["X-Other"]!.GetValue<string>());
        Assert.Equal("Bearer x", receiving!["headers"]!["Authorization"]!.GetValue<string>());
    }

    [Fact]
    public async Task VerifiedPrincipal_IsASafeSubsetInTheData_TheTokenOnlyOnTheCallerContext()
    {
        var principal = new VerifiedPrincipal("sub-1", TenantId, "a@example.com", "A", ["Role1"]);
        var service = CreateService(new AllowAllCallerCheck(new TriggerCallerContext(principal, "raw-token-value")));
        JsonNode? data = null;
        TriggerCallerContext? caller = null;
        service.CreateRoute(new HttpRouteOptions("/who", HttpMethod.Get, (input, c) =>
        {
            data = input;
            caller = c;
            return Task.FromResult<JsonNode?>(null);
        }, false, []));

        await service.SendRequestAsync(Request("GET", $"/{TenantId}/who"));

        Assert.Equal("sub-1", data!["principal"]!["subjectId"]!.GetValue<string>());
        Assert.Equal("Role1", data["principal"]!["roles"]![0]!.GetValue<string>());
        Assert.DoesNotContain("raw-token-value", data.ToJsonString());
        Assert.Equal("raw-token-value", caller!.RawAccessToken);
    }

    [Fact]
    public async Task ResponseIsWrittenAsJson_ThroughTheGuard()
    {
        _service.CreateRoute(Route("/echo", HttpMethod.Post, input =>
        {
            var root = input.DeepClone().AsObject();
            root["result"] = "ok";
            return Task.FromResult<JsonNode?>(root);
        }));
        var context = Request("POST", $"/{TenantId}/echo", "{\"secret\":\"body-marker\"}", "application/json");
        context.Request.Headers["X-Marker"] = "header-marker";

        await _service.SendRequestAsync(context);

        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Equal("{\"result\":\"ok\"}", await ReadBodyAsync(context));
    }

    [Fact]
    public async Task NullResult_WritesNoBody()
    {
        _service.CreateRoute(Route("/null", HttpMethod.Get, _ => Task.FromResult<JsonNode?>(null)));
        var context = Request("GET", $"/{TenantId}/null");

        await _service.SendRequestAsync(context);

        Assert.Equal(0, context.Response.Body.Length);
    }

    private sealed class OrchestratorException(string message, Exception? inner = null)
        : DataPipelineException(message, inner!);

    [Fact]
    public async Task NodeThrows_Answers500WithTheNodesMessageOnly()
    {
        var nodeError = new PipelineExecutionException("The node said no");
        _service.CreateRoute(Route("/throws", HttpMethod.Post, _ =>
            throw new OrchestratorException($"Error in node 'A[0]': {nodeError.Message}", nodeError)));
        var context = Request("POST", $"/{TenantId}/throws", "body-marker", "text/plain");

        Assert.True(await _service.SendRequestAsync(context));

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("{\"errorMessage\":\"The node said no\"}", await ReadBodyAsync(context));
    }

    // Moved from octo-mesh-adapter with the route service; assertions unchanged. The mesh adapter's own exception
    // type is replaced by a PipelineExecutionException with a message of the same kind.
    [Fact]
    public void ExtractNodeErrorMessage_UnwrapsToTheInnermostPipelineException()
    {
        var inner = new PipelineExecutionException("Mail folder channel 'Exchange' is not supported");
        var wrapped = new OrchestratorException(
            $"Error in node 'ForEach[1]': Error in node 'ListMailFolders[0]': {inner.Message}",
            new OrchestratorException($"Error in node 'ListMailFolders[0]': {inner.Message}", inner));

        Assert.Equal(inner.Message, HttpRouteService.ExtractNodeErrorMessage(wrapped));
    }

    // Moved from octo-mesh-adapter with the route service; assertions unchanged.
    [Fact]
    public void ExtractNodeErrorMessage_StripsThePrefixChainWhenNoPipelineExceptionIsInside()
    {
        var wrapped = new OrchestratorException(
            "Error in node 'ForEach[1]': Error in node 'MakeHttpRequest[2]': Object reference not set",
            new NullReferenceException("Object reference not set"));

        Assert.Equal("Object reference not set", HttpRouteService.ExtractNodeErrorMessage(wrapped));
        // A prefix that is not the orchestrator's stays as it is.
        Assert.Equal("Error in node without the colon", HttpRouteService.ExtractNodeErrorMessage(
            new OrchestratorException("Error in node without the colon")));
        Assert.Equal("Exception", HttpRouteService.ExtractNodeErrorMessage(new Exception("")));
    }

    // Moved from octo-mesh-adapter (FromHttpRequestJsonMediaTypeTests) with the route service; assertions unchanged.
    [Theory]
    [InlineData("application/json", true)]
    [InlineData("application/json; charset=utf-8", true)]
    [InlineData("APPLICATION/JSON ; charset=\"utf-8\"", true)]
    [InlineData("application/ld+json", true)]
    [InlineData("application/merge-patch+json", true)]
    [InlineData("text/json", false)]
    [InlineData("text/plain", false)]
    [InlineData("application/jsonx", false)]
    [InlineData("application/x-json-stream", false)]
    [InlineData("application/vnd.foo+jsonx", false)]
    [InlineData("multipart/form-data; boundary=x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("not a media type", false)]
    public void IsJsonMediaType_ComparesTheMediaTypeWithoutParameters(string? contentType, bool expected)
    {
        Assert.Equal(expected, HttpRouteService.IsJsonMediaType(contentType));
    }

    [Fact]
    public async Task EveryAnsweredRequest_IsAudited_WithRouteMethodStatusAndDuration()
    {
        _service.CreateRoute(Route("/ok", HttpMethod.Post, _ => Task.FromResult<JsonNode?>(new JsonObject())));
        _service.CreateRoute(Route("/fail", HttpMethod.Post, _ => throw new InvalidOperationException("x")));

        var ok = Request("POST", $"/{TenantId}/ok");
        ok.Request.QueryString = new QueryString("?q=query-marker");
        await _service.SendRequestAsync(ok);
        await _service.SendRequestAsync(Request("POST", $"/{TenantId}/fail"));

        Assert.Collection(_audit.Completed,
            e => Assert.Equal(("/ok", "POST", 200), (e.Route, e.Method, e.StatusCode)),
            e => Assert.Equal(("/fail", "POST", 500), (e.Route, e.Method, e.StatusCode)));
        Assert.All(_audit.Completed, e => Assert.True(e.Duration >= TimeSpan.Zero));
    }

    [Fact]
    public async Task RouteTable_ChangedWhileRequestsAreAnswered_StaysConsistent()
    {
        // The table is read by every request while trigger nodes publish and remove routes. With a plain
        // Dictionary this races (lost routes, enumeration errors in the method check); the stable route must always
        // answer and no request may fail.
        var stableCalls = 0;
        _service.CreateRoute(Route("/stable", HttpMethod.Post, _ =>
        {
            Interlocked.Increment(ref stableCalls);
            return Task.FromResult<JsonNode?>(null);
        }));
        const int writers = 4;
        const int rounds = 500;
        var cancellation = TestContext.Current.CancellationToken;

        var writerTasks = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < rounds; i++)
            {
                using var handle = _service.CreateRoute(Route($"/churn-{w}-{i}", HttpMethod.Post,
                    _ => Task.FromResult<JsonNode?>(null)));
            }
        }, cancellation));
        var readerTasks = Enumerable.Range(0, writers).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < rounds; i++)
            {
                Assert.True(await _service.SendRequestAsync(Request("POST", $"/{TenantId}/stable")));
                // A known path with another method enumerates the table.
                Assert.False(await _service.SendRequestAsync(Request("GET", $"/{TenantId}/missing-{i}")));
            }
        }, cancellation));

        await Task.WhenAll(writerTasks.Concat(readerTasks));

        Assert.Equal(writers * rounds, stableCalls);
        // Every churned route was removed again: publishing all of them anew succeeds.
        for (var w = 0; w < writers; w++)
        {
            _service.CreateRoute(Route($"/churn-{w}-0", HttpMethod.Post, _ => Task.FromResult<JsonNode?>(null)));
        }
    }

    [Fact]
    public async Task StaleHandle_DoesNotRemoveTheRouteItsSuccessorPublished()
    {
        // A configuration update replaces the pipeline: the old node's handle may be disposed again (or late) after
        // the new node published the same method and path.
        var oldHandle = _service.CreateRoute(Route("/orders", HttpMethod.Post,
            _ => Task.FromResult<JsonNode?>(new JsonObject { ["version"] = 1 })));
        oldHandle.Dispose();
        using var newHandle = _service.CreateRoute(Route("/orders", HttpMethod.Post,
            _ => Task.FromResult<JsonNode?>(new JsonObject { ["version"] = 2 })));

        oldHandle.Dispose();

        var context = Request("POST", $"/{TenantId}/orders");
        Assert.True(await _service.SendRequestAsync(context));
        Assert.Equal("{\"version\":2}", await ReadBodyAsync(context));
        Assert.False(_service.RemoveRoute(Route("/orders", HttpMethod.Post, _ => Task.FromResult<JsonNode?>(null))));
    }

    [Fact]
    public async Task ConfigurationUpdates_WhileRequestsAreAnswered_KeepTheLatestRoute()
    {
        // Repeated configuration updates replace the route of the same pipeline while requests arrive. Each update
        // disposes the old handle from two places at once (stop and a late clean-up). No request may fail, every
        // answered request runs exactly one version, and after the last update the last version answers.
        const int updates = 300;
        const int readers = 4;
        var cancellation = TestContext.Current.CancellationToken;
        var executions = 0;
        var answered = 0;
        var done = false;

        HttpRouteOptions Version(int version) => Route("/orders", HttpMethod.Post, _ =>
        {
            Interlocked.Increment(ref executions);
            return Task.FromResult<JsonNode?>(new JsonObject { ["version"] = version });
        });

        var current = _service.CreateRoute(Version(0));
        var writer = Task.Run(async () =>
        {
            for (var v = 1; v <= updates; v++)
            {
                var previous = current;
                await Task.WhenAll(Task.Run(previous.Dispose, cancellation), Task.Run(previous.Dispose, cancellation));
                current = _service.CreateRoute(Version(v));
                previous.Dispose();
            }

            Volatile.Write(ref done, true);
        }, cancellation);
        var readerTasks = Enumerable.Range(0, readers).Select(_ => Task.Run(async () =>
        {
            while (!Volatile.Read(ref done))
            {
                var context = Request("POST", $"/{TenantId}/orders");
                if (await _service.SendRequestAsync(context))
                {
                    Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
                    Assert.StartsWith("{\"version\":", await ReadBodyAsync(context));
                    Interlocked.Increment(ref answered);
                }
            }
        }, cancellation)).ToArray();

        await Task.WhenAll(readerTasks.Append(writer));

        Assert.Equal(answered, executions);
        var last = Request("POST", $"/{TenantId}/orders");
        Assert.True(await _service.SendRequestAsync(last));
        Assert.Equal($"{{\"version\":{updates}}}", await ReadBodyAsync(last));
        current.Dispose();
        Assert.False(await _service.SendRequestAsync(Request("POST", $"/{TenantId}/orders")));
    }

    private sealed class RefusingCallerCheck : IHttpRouteCallerCheck
    {
        public void ValidateRoute(HttpRouteOptions route) => throw new HttpRouteException("refused");

        public Task<TriggerCallerContext?> AuthorizeAsync(HttpContext context, HttpRouteOptions route) =>
            throw new InvalidOperationException("not reached");

        public bool IsWithheldHeader(string headerName) => false;
    }
}
