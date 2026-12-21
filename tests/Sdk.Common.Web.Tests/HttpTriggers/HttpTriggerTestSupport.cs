using System.Text;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace Sdk.Common.Web.Tests.HttpTriggers;

internal static class HttpTriggerTestSupport
{
    public const string TenantId = "testTenant";

    public static HttpRouteService CreateService(IHttpRouteCallerCheck callerCheck, IHttpRouteAudit? audit = null,
        ILogger<HttpRouteService>? logger = null, string[]? allowedOrigins = null)
    {
        return new HttpRouteService(Options.Create(new AdapterOptions { DedicatedTenantId = TenantId }),
            Options.Create(new HttpTriggerOptions { AllowedOrigins = allowedOrigins ?? [] }), callerCheck,
            audit ?? new RecordingAudit(), logger ?? NullLogger<HttpRouteService>.Instance);
    }

    public static HttpRouteOptions Route(string path, HttpMethod method, Func<JsonNode, Task<JsonNode?>> execute,
        bool allowAnonymous = true, string[]? requiredRoles = null, bool receivesCredentialHeaders = false,
        bool parsesJsonMediaTypes = false)
    {
        return new HttpRouteOptions(path, method, (input, _) => execute(input), allowAnonymous, requiredRoles ?? [],
            receivesCredentialHeaders, parsesJsonMediaTypes);
    }

    public static DefaultHttpContext Request(string method, string path, string? body = null,
        string? contentType = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        if (body != null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = contentType;
        }

        return context;
    }

    public static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }
}

/// <summary>A caller check that lets every caller in with a fixed caller context.</summary>
internal sealed class AllowAllCallerCheck(TriggerCallerContext? caller = null) : IHttpRouteCallerCheck
{
    public void ValidateRoute(HttpRouteOptions route)
    {
    }

    public Task<TriggerCallerContext?> AuthorizeAsync(HttpContext context, HttpRouteOptions route) =>
        Task.FromResult<TriggerCallerContext?>(caller ?? TriggerCallerContext.Anonymous);

    public bool IsWithheldHeader(string headerName) => false;
}

internal sealed class RecordingAudit : IHttpRouteAudit
{
    public List<(string TenantId, HttpRouteOptions Route)> Registered { get; } = [];
    public List<HttpRouteAuditEntry> Completed { get; } = [];

    public Task RouteRegisteredAsync(string tenantId, HttpRouteOptions route)
    {
        lock (Registered)
        {
            Registered.Add((tenantId, route));
        }

        return Task.CompletedTask;
    }

    public Task RequestCompletedAsync(HttpRouteAuditEntry entry)
    {
        lock (Completed)
        {
            Completed.Add(entry);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Keeps every log line: the formatted message and the values of its structured properties.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, IReadOnlyList<string?> Values)> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? pairs.Select(p => p.Value?.ToString()).ToList()
            : [];
        lock (Lines)
        {
            Lines.Add((logLevel, formatter(state, exception), values));
        }
    }
}
