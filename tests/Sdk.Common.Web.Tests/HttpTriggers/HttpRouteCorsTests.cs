using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Microsoft.AspNetCore.Http;
using static Sdk.Common.Web.Tests.HttpTriggers.HttpTriggerTestSupport;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace Sdk.Common.Web.Tests.HttpTriggers;

/// <summary>
/// Browser pages of another origin may call a route only when that origin is configured; with no origin configured
/// no CORS header is written and a preflight is not answered as allowed.
/// </summary>
public class HttpRouteCorsTests
{
    private const string KioskOrigin = "http://localhost:5173";
    private const string Path = "/orders";

    private int _executions;

    private HttpRouteService CreateRoute(params string[] allowedOrigins)
    {
        var service = CreateService(new AllowAllCallerCheck(), allowedOrigins: allowedOrigins);
        service.CreateRoute(Route(Path, HttpMethod.Post, _ =>
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        }));
        return service;
    }

    private static DefaultHttpContext Preflight(string origin, string requestedMethod = "POST")
    {
        var context = Request("OPTIONS", $"/{TenantId}{Path}");
        context.Request.Headers.Origin = origin;
        context.Request.Headers.AccessControlRequestMethod = requestedMethod;
        context.Request.Headers.AccessControlRequestHeaders = "content-type, x-octo-site-token";
        return context;
    }

    private static DefaultHttpContext Post(string? origin)
    {
        var context = Request("POST", $"/{TenantId}{Path}", "{}", "application/json");
        if (origin != null)
        {
            context.Request.Headers.Origin = origin;
        }

        return context;
    }

    [Fact]
    public async Task ConfiguredOrigin_Preflight_IsAnswered204_WithTheCorsHeaders_AndRunsNoPipeline()
    {
        var service = CreateRoute(KioskOrigin);

        var context = Preflight(KioskOrigin);

        Assert.True(await service.SendRequestAsync(context));
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
        Assert.Equal(KioskOrigin, context.Response.Headers.AccessControlAllowOrigin.ToString());
        Assert.Equal("POST", context.Response.Headers.AccessControlAllowMethods.ToString());
        Assert.Contains(SiteTokenCallerCheck.SiteTokenHeader,
            context.Response.Headers.AccessControlAllowHeaders.ToString());
        Assert.Equal("Origin", context.Response.Headers.Vary.ToString());
        Assert.Equal(0, _executions);
    }

    [Fact]
    public async Task ConfiguredOrigin_Request_GetsAllowOrigin_AndRunsThePipeline()
    {
        var service = CreateRoute("HTTP://LOCALHOST:5173/");

        var context = Post(KioskOrigin);

        Assert.True(await service.SendRequestAsync(context));
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(KioskOrigin, context.Response.Headers.AccessControlAllowOrigin.ToString());
        Assert.Equal(1, _executions);
    }

    [Fact]
    public async Task NoOriginConfigured_NoneIsAllowed()
    {
        var service = CreateRoute();

        var preflight = Preflight(KioskOrigin);
        var request = Post(KioskOrigin);

        // The preflight keeps the empty 200 of a known path with another method, without any CORS header, so the
        // browser does not send the request.
        Assert.True(await service.SendRequestAsync(preflight));
        Assert.Equal(StatusCodes.Status200OK, preflight.Response.StatusCode);
        Assert.False(preflight.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
        Assert.False(preflight.Response.Headers.ContainsKey("Access-Control-Allow-Methods"));

        Assert.True(await service.SendRequestAsync(request));
        Assert.False(request.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("http://localhost:5174")]
    [InlineData("https://localhost:5173")]
    [InlineData("http://localhost:5173.attacker.example")]
    [InlineData("null")]
    [InlineData("")]
    public async Task OtherOrigin_IsNotAllowed(string origin)
    {
        var service = CreateRoute(KioskOrigin);

        var preflight = Preflight(origin);
        var request = Post(origin);

        Assert.True(await service.SendRequestAsync(preflight));
        Assert.NotEqual(StatusCodes.Status204NoContent, preflight.Response.StatusCode);
        Assert.False(preflight.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));

        Assert.True(await service.SendRequestAsync(request));
        Assert.False(request.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task WildcardConfigured_MatchesNothing()
    {
        var service = CreateRoute("*");

        var request = Post(KioskOrigin);

        Assert.True(await service.SendRequestAsync(request));
        Assert.False(request.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task PreflightForAMethodWithoutRoute_IsNotAllowed()
    {
        var service = CreateRoute(KioskOrigin);

        var preflight = Preflight(KioskOrigin, "DELETE");

        Assert.True(await service.SendRequestAsync(preflight));
        Assert.NotEqual(StatusCodes.Status204NoContent, preflight.Response.StatusCode);
        Assert.False(preflight.Response.Headers.ContainsKey("Access-Control-Allow-Methods"));
    }

    [Fact]
    public async Task PreflightOnAnUnknownPath_GoesToTheNextMiddleware()
    {
        var service = CreateRoute(KioskOrigin);

        var preflight = Request("OPTIONS", $"/{TenantId}/unknown");
        preflight.Request.Headers.Origin = KioskOrigin;
        preflight.Request.Headers.AccessControlRequestMethod = "POST";

        Assert.False(await service.SendRequestAsync(preflight));
    }

    [Fact]
    public async Task RepeatedOriginHeader_IsNotAllowed()
    {
        var service = CreateRoute(KioskOrigin);

        var request = Post(null);
        request.Request.Headers.Origin = new[] { KioskOrigin, KioskOrigin };

        Assert.True(await service.SendRequestAsync(request));
        Assert.False(request.Response.Headers.ContainsKey("Access-Control-Allow-Origin"));
    }
}
