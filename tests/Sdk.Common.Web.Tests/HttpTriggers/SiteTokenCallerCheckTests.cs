using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Sdk.Common.Web.Tests.HttpTriggers.HttpTriggerTestSupport;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace Sdk.Common.Web.Tests.HttpTriggers;

/// <summary>
/// The default caller check: every route needs the site token, no route may require roles, and without a configured
/// token every route is refused (fail closed). Tokens are generated per test run.
/// </summary>
public class SiteTokenCallerCheckTests
{
    private const string Path = "/api/local";

    private readonly RecordingAudit _audit = new();
    private readonly string _siteToken = NewToken();

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private HttpRouteService CreateSiteTokenService(string? siteToken)
    {
        var check = new SiteTokenCallerCheck(Options.Create(new HttpTriggerOptions { SiteToken = siteToken }),
            NullLogger<SiteTokenCallerCheck>.Instance);
        return CreateService(check, _audit);
    }

    private static DefaultHttpContext Call(string method = "POST", params string[] siteTokens)
    {
        var context = Request(method, $"/{TenantId}{Path}");
        if (siteTokens.Length > 0)
        {
            context.Request.Headers[SiteTokenCallerCheck.SiteTokenHeader] = siteTokens;
        }

        return context;
    }

    private static HttpRouteOptions Recording(Action<JsonNode> onCall, bool allowAnonymous = true) =>
        Route(Path, HttpMethod.Post, input =>
        {
            onCall(input);
            return Task.FromResult<JsonNode?>(null);
        }, allowAnonymous);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task NoSiteTokenConfigured_RefusesEveryCall_FailClosed(string? configured)
    {
        var service = CreateSiteTokenService(configured);
        var executed = false;
        service.CreateRoute(Recording(_ => executed = true));

        // Whatever the caller presents, also the empty value that would match an empty configuration.
        foreach (var context in new[] { Call(siteTokens: NewToken()), Call(siteTokens: ""), Call() })
        {
            Assert.True(await service.SendRequestAsync(context));
            Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        }

        Assert.False(executed);
        Assert.All(_audit.Completed, e => Assert.Equal(403, e.StatusCode));
    }

    [Fact]
    public async Task MissingWrongOrRepeatedToken_Refuses401_AlsoOnAnAnonymousRoute()
    {
        var service = CreateSiteTokenService(_siteToken);
        var executed = false;
        service.CreateRoute(Recording(_ => executed = true, allowAnonymous: true));

        foreach (var context in new[]
                 {
                     Call(), Call(siteTokens: NewToken()), Call(siteTokens: _siteToken + "x"),
                     Call(siteTokens: [_siteToken, _siteToken])
                 })
        {
            Assert.True(await service.SendRequestAsync(context));
            Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        }

        Assert.False(executed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorrectToken_RunsThePipeline_WithoutTheTokenInTheData(bool allowAnonymous)
    {
        var service = CreateSiteTokenService(_siteToken);
        JsonNode? data = null;
        service.CreateRoute(Recording(input => data = input, allowAnonymous));

        var context = Call(siteTokens: _siteToken);
        context.Request.Headers["X-Other"] = "kept";

        Assert.True(await service.SendRequestAsync(context));
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("kept", data!["headers"]!["X-Other"]!.GetValue<string>());
        Assert.DoesNotContain(_siteToken, data.ToJsonString());
        Assert.Null(data["headers"]![SiteTokenCallerCheck.SiteTokenHeader]);
    }

    [Fact]
    public async Task SiteTokenHeader_IsWithheld_AlsoFromARouteThatReceivesCredentialHeaders()
    {
        var service = CreateSiteTokenService(_siteToken);
        JsonNode? data = null;
        service.CreateRoute(Route(Path, HttpMethod.Post, input =>
        {
            data = input;
            return Task.FromResult<JsonNode?>(null);
        }, receivesCredentialHeaders: true));

        var context = Call(siteTokens: _siteToken);
        context.Request.Headers.Authorization = "Bearer forwarded";
        await service.SendRequestAsync(context);

        Assert.Equal("Bearer forwarded", data!["headers"]!["Authorization"]!.GetValue<string>());
        Assert.DoesNotContain(_siteToken, data.ToJsonString());
    }

    [Fact]
    public async Task AuthenticatedUserOnTheRequest_IsNotPassedOn()
    {
        var service = CreateSiteTokenService(_siteToken);
        JsonNode? data = null;
        TriggerCallerContext? caller = null;
        service.CreateRoute(new HttpRouteOptions(Path, HttpMethod.Post, (input, c) =>
        {
            data = input;
            caller = c;
            return Task.FromResult<JsonNode?>(null);
        }, true, []));

        var context = Call(siteTokens: _siteToken);
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "someone")], "Bearer"));
        context.Request.Headers.Authorization = "Bearer some-token";
        await service.SendRequestAsync(context);

        Assert.Null(data!["principal"]);
        // The route service adds only the end of the request.
        Assert.Equal(TriggerCallerContext.Anonymous, caller! with { RequestAborted = CancellationToken.None });
    }

    [Fact]
    public void RouteWithRequiredRoles_IsRefusedWhenPublished()
    {
        var service = CreateSiteTokenService(_siteToken);

        var ex = Assert.Throws<HttpRouteException>(() => service.CreateRoute(Route(Path, HttpMethod.Post,
            _ => Task.FromResult<JsonNode?>(null), allowAnonymous: false, requiredRoles: ["Clerk"])));

        Assert.Contains("requires roles", ex.Message);
    }

    [Fact]
    public async Task WrongMethod_KeepsTheEmpty200_WithoutAToken()
    {
        var service = CreateSiteTokenService(_siteToken);
        var executed = false;
        service.CreateRoute(Recording(_ => executed = true));

        var context = Call("GET");

        Assert.True(await service.SendRequestAsync(context));
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.False(executed);
    }

    [Fact]
    public void SiteTokenMatches_ComparesExactly()
    {
        Assert.True(SiteTokenCallerCheck.SiteTokenMatches(_siteToken, _siteToken));
        Assert.False(SiteTokenCallerCheck.SiteTokenMatches(_siteToken, _siteToken.ToLowerInvariant() + "a"));
        Assert.False(SiteTokenCallerCheck.SiteTokenMatches(_siteToken, ""));
        Assert.False(SiteTokenCallerCheck.SiteTokenMatches(_siteToken, null));
    }
}
