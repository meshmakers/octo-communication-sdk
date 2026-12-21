using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Sdk.Common.Web.Tests.HttpTriggers.HttpTriggerTestSupport;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace Sdk.Common.Web.Tests.HttpTriggers;

/// <summary>
/// The default audit logs route, method, status and duration - never a request body, header, token or query value.
/// </summary>
public class LogOnlyHttpRouteAuditTests
{
    private const string BodyMarker = "body-marker-value";
    private const string HeaderMarker = "header-marker-value";
    private const string QueryMarker = "query-marker-value";
    private const string BearerMarker = "bearer-marker-value";

    [Fact]
    public async Task AuditLines_NameRouteMethodStatusAndDuration_AndNoRequestValue()
    {
        var siteToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var wrongToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var auditLogger = new RecordingLogger<LogOnlyHttpRouteAudit>();
        var audit = new LogOnlyHttpRouteAudit(auditLogger);
        var check = new SiteTokenCallerCheck(Options.Create(new HttpTriggerOptions { SiteToken = siteToken }),
            NullLogger<SiteTokenCallerCheck>.Instance);
        var service = CreateService(check, audit);
        var route = Route("/v1/items", HttpMethod.Post, input =>
            Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = input["body"]!.DeepClone() }));
        service.CreateRoute(route);
        await audit.RouteRegisteredAsync(TenantId, route);

        foreach (var token in new[] { siteToken, wrongToken })
        {
            var context = Request("POST", $"/{TenantId}/v1/items", $"{{\"v\":\"{BodyMarker}\"}}",
                "application/json");
            context.Request.Headers[SiteTokenCallerCheck.SiteTokenHeader] = token;
            context.Request.Headers["X-Marker"] = HeaderMarker;
            context.Request.Headers.Authorization = $"Bearer {BearerMarker}";
            context.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString($"?q={QueryMarker}");
            Assert.True(await service.SendRequestAsync(context));
        }

        Assert.Equal(3, auditLogger.Lines.Count);
        Assert.Equal("Route POST /v1/items registered", auditLogger.Lines[0].Message);
        Assert.StartsWith("Route POST /v1/items answered 200 in ", auditLogger.Lines[1].Message);
        Assert.StartsWith("Route POST /v1/items answered 401 in ", auditLogger.Lines[2].Message);

        string[] forbidden = [BodyMarker, HeaderMarker, QueryMarker, BearerMarker, siteToken, wrongToken, TenantId];
        foreach (var (_, message, values) in auditLogger.Lines)
        {
            foreach (var value in forbidden)
            {
                Assert.DoesNotContain(value, message);
                Assert.DoesNotContain(values, v => v != null && v.Contains(value));
            }
        }
    }
}
