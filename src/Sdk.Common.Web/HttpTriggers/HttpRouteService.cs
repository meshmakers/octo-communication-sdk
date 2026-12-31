using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     The route table of the HTTP triggers: publishes routes under the adapter's tenant prefix
///     (<c>/{tenant}{route}</c>), checks the caller through <see cref="IHttpRouteCallerCheck" />, turns the request
///     into pipeline data, runs the pipeline and answers with its result, passed through
///     <see cref="HttpResponseGuard" />. Every answered request goes to <see cref="IHttpRouteAudit" />.
/// </summary>
/// <remarks>
///     The table is read by requests while trigger nodes publish and remove routes, so it is a concurrent dictionary.
///     A handle removes only the route it published, so a pipeline that is replaced by a configuration update cannot
///     remove the route its successor published on the same path.
///     A known path with another method is answered with an empty 200 (behaviour of the released node version).
///     Browser callers of another origin get CORS headers only for the origins of
///     <see cref="HttpTriggerOptions.AllowedOrigins" />; with none configured no CORS header is ever written.
/// </remarks>
public partial class HttpRouteService(
    IOptions<AdapterOptions> adapterOptions,
    IOptions<HttpTriggerOptions> triggerOptions,
    IHttpRouteCallerCheck callerCheck,
    IHttpRouteAudit audit,
    ILogger<HttpRouteService> logger) : IHttpRouteService
{
    /// <summary>Request headers a browser page of an allowed origin may send to a route.</summary>
    internal const string CorsAllowedHeaders = "Content-Type, Authorization, " + SiteTokenCallerCheck.SiteTokenHeader;

    /// <summary>How long a browser may cache the answer of a preflight request, in seconds.</summary>
    internal const string CorsMaxAgeSeconds = "600";

    private readonly ConcurrentDictionary<(string Method, string Uri), HttpRouteOptions> _routes = new();
    private readonly ConcurrentDictionary<string, byte> _reportedRemovals = new();

    /// <summary>
    ///     Withheld from the pipeline data unless the trigger opted in via
    ///     <see cref="HttpRouteOptions.ReceivesCredentialHeaders" />, because the data root is echoed back in the
    ///     response, persistable and forwardable by any node.
    /// </summary>
    private static readonly HashSet<string> CredentialHeaders =
        new(StringComparer.OrdinalIgnoreCase) { "Authorization", "Proxy-Authorization", "Cookie" };

    /// <inheritdoc />
    public HttpRouteHandle CreateRoute(HttpRouteOptions options)
    {
        callerCheck.ValidateRoute(options);

        if (!_routes.TryAdd(Key(options.Method.ToString(), GetUri(options.Route)), options))
        {
            throw HttpRouteException.RouteAlreadyExists(options.Route);
        }

        return new HttpRouteHandle(this, options);
    }

    /// <inheritdoc />
    public void RemoveRoute(HttpMethod method, string uri)
    {
        _routes.TryRemove(Key(method.ToString(), GetUri(uri)), out _);
    }

    /// <inheritdoc />
    public bool RemoveRoute(HttpRouteOptions options)
    {
        return _routes.TryRemove(
            new KeyValuePair<(string Method, string Uri), HttpRouteOptions>(
                Key(options.Method.ToString(), GetUri(options.Route)), options));
    }

    /// <inheritdoc />
    public async Task<bool> SendRequestAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";
        var lowerPath = path.ToLowerInvariant();
        var allowedOrigin = AllowedOrigin(context);
        if (allowedOrigin != null && TryAnswerPreflight(context, lowerPath, allowedOrigin))
        {
            return true;
        }

        var key = Key(context.Request.Method, lowerPath);
        if (!_routes.TryGetValue(key, out var route))
        {
            // A known path with another method: the empty 200 of the released node version. Only another method
            // counts: a configuration update may publish this very method again right after the lookup, and that
            // request must not get an empty 200 instead of the pipeline's answer.
            return _routes.Keys.Any(k => k.Uri == lowerPath && k.Method != key.Method);
        }

        if (allowedOrigin != null)
        {
            // Written before the answer starts, so also a refused or failed call can be read by the page.
            context.Response.Headers.AccessControlAllowOrigin = allowedOrigin;
            context.Response.Headers.Vary = "Origin";
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await AnswerAsync(context, route, lowerPath);
        }
        finally
        {
            stopwatch.Stop();
            await audit.RequestCompletedAsync(new HttpRouteAuditEntry(route.Route,
                route.Method.ToString().ToUpperInvariant(), context.Response.StatusCode, stopwatch.Elapsed));
        }

        return true;
    }

    private async Task AnswerAsync(HttpContext context, HttpRouteOptions route, string path)
    {
        var callerContext = await callerCheck.AuthorizeAsync(context, route);
        if (callerContext == null)
        {
            return;
        }

        JsonObject input = new()
        {
            ["path"] = path,
            ["method"] = route.Method.ToString().ToUpper()
        };

        // The verified caller: a safe subset only - the data root is echoed in the HTTP response and persistable, so
        // no token material may ever travel with it. Exposed to pipeline authors as $.principal.
        if (callerContext.Principal is { } principal)
        {
            var rolesArray = new JsonArray();
            foreach (var role in principal.Roles)
            {
                rolesArray.Add(role);
            }

            input["principal"] = new JsonObject
            {
                ["subjectId"] = principal.SubjectId,
                ["tenantId"] = principal.TenantId,
                ["email"] = principal.Email,
                ["name"] = principal.Name,
                ["roles"] = rolesArray
            };
        }

        AddHeaders(context, route, input);
        await AddBodyAsync(context, route, input);
        AddQuery(context, input);

        // Remember what the request looked like, so a whole copy of it can be recognised in the response even after
        // the pipeline moved it somewhere else.
        var envelope = HttpResponseGuard.RequestEnvelope.Capture(input);

        JsonNode? r;
        try
        {
            r = await route.ExecuteFunc(input, callerContext with { RequestAborted = context.RequestAborted });
        }
        catch (PipelineRunRefusedException refusal)
        {
            await AnswerRefusalAsync(context, refusal, path);
            return;
        }
        catch (Exception ex)
        {
            // The node's message is the one thing the caller can act on, so it becomes the error body; never the
            // stack or the type name.
            var message = ExtractNodeErrorMessage(ex);
            logger.LogPipelineRunFailure(ex, "Route {Method} {Path} failed: {Message}", context.Request.Method, path,
                message);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = MimeTypes.MimeTypeJson;
            await context.Response.WriteAsync(new JsonObject { ["errorMessage"] = message }.ToJsonString());
            return;
        }

        if (r != null)
        {
            LogRemovedOnce(route, HttpResponseGuard.Apply(r, envelope));
            context.Response.ContentType = MimeTypes.MimeTypeJson;
            await context.Response.WriteAsync(r.ToJsonString());
        }
    }

    /// <summary>
    ///     409 for a start the <c>concurrency</c> setting of the trigger refused: nothing ran, the caller can try again.
    /// </summary>
    private async Task AnswerRefusalAsync(HttpContext context, PipelineRunRefusedException refusal, string path)
    {
        logger.LogWarning("Route {Method} {Path} did not start its pipeline: {Reason}", context.Request.Method, path,
            refusal.Message);
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        if (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        context.Response.ContentType = MimeTypes.MimeTypeJson;
        await context.Response.WriteAsync(new JsonObject
        {
            ["errorMessage"] = refusal.Message,
            ["errorCode"] = refusal.ErrorCode,
            ["activeExecutionId"] = refusal.ActiveRun?.PipelineExecutionId.ToString()
        }.ToJsonString());
    }

    private void AddHeaders(HttpContext context, HttpRouteOptions route, JsonObject input)
    {
        // Request headers let trigger nodes authenticate the caller themselves; existing nodes ignore the field.
        if (context.Request.Headers.Count == 0)
        {
            return;
        }

        var headers = new JsonObject();
        foreach (var (headerKey, headerValue) in context.Request.Headers)
        {
            if (!route.ReceivesCredentialHeaders && CredentialHeaders.Contains(headerKey))
            {
                continue;
            }

            // A credential of the caller check itself: no route receives it, not even one that receives the
            // credential headers.
            if (callerCheck.IsWithheldHeader(headerKey))
            {
                continue;
            }

            headers[headerKey] = headerValue.ToString();
        }

        input["headers"] = headers;
    }

    private static async Task AddBodyAsync(HttpContext context, HttpRouteOptions route, JsonObject input)
    {
        if (!(context.Request.ContentLength > 0))
        {
            return;
        }

        if (context.Request.ContentType == MimeTypes.MimeTypeJson)
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var bodyText = await reader.ReadToEndAsync();
            input["body"] = JsonNode.Parse(bodyText);
        }
        else if (route.ParsesJsonMediaTypes && IsJsonMediaType(context.Request.ContentType))
        {
            // A JSON media type with parameters or a +json suffix. A body that is no valid JSON keeps the shape
            // these requests had before: text with contentType and contentLength.
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var bodyText = await reader.ReadToEndAsync();
            if (TryParseJson(bodyText, out var parsed))
            {
                input["body"] = parsed;
            }
            else
            {
                input["body"] = bodyText;
                input["contentType"] = context.Request.ContentType;
                input["contentLength"] = context.Request.ContentLength;
            }
        }
        else if (context.Request.ContentType == MimeTypes.MimeText)
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            input["body"] = await reader.ReadToEndAsync();
        }
        else if (context.Request.ContentType?.StartsWith("multipart/form-data") == true)
        {
            await AddFormAsync(context, input);
        }
        else
        {
            // Binary data and other content types.
            using var memoryStream = new MemoryStream();
            await context.Request.Body.CopyToAsync(memoryStream);
            var bytes = memoryStream.ToArray();

            var contentType = context.Request.ContentType ?? string.Empty;
            if (IsTextBasedContentType(contentType))
            {
                try
                {
                    input["body"] = Encoding.UTF8.GetString(bytes);
                }
                catch
                {
                    input["body"] = Convert.ToBase64String(bytes);
                    input["bodyEncoding"] = "base64";
                }
            }
            else
            {
                input["body"] = Convert.ToBase64String(bytes);
                input["bodyEncoding"] = "base64";
            }

            input["contentType"] = context.Request.ContentType;
            input["contentLength"] = context.Request.ContentLength;
        }
    }

    private static async Task AddFormAsync(HttpContext context, JsonObject input)
    {
        var files = new JsonArray();
        var formData = new JsonObject();

        foreach (var file in context.Request.Form.Files)
        {
            using var memoryStream = new MemoryStream();
            await file.CopyToAsync(memoryStream);
            files.Add(new JsonObject
            {
                ["fileName"] = file.FileName,
                ["contentType"] = file.ContentType,
                ["length"] = file.Length,
                ["data"] = Convert.ToBase64String(memoryStream.ToArray()),
                ["encoding"] = "base64"
            });
        }

        foreach (var (formKey, formValue) in context.Request.Form)
        {
            if (formValue.Count == 1)
            {
                formData[formKey] = formValue[0];
            }
            else
            {
                var arr = new JsonArray();
                foreach (var v in formValue)
                {
                    arr.Add(v);
                }

                formData[formKey] = arr;
            }
        }

        if (files.Count > 0)
        {
            input["files"] = files;
        }

        if (formData.Count > 0)
        {
            input["formData"] = formData;
        }

        input["contentType"] = context.Request.ContentType;
    }

    private static void AddQuery(HttpContext context, JsonObject input)
    {
        if (context.Request.Query.Count == 0)
        {
            return;
        }

        var query = new JsonObject();
        foreach (var (queryKey, value) in context.Request.Query)
        {
            if (value.Count == 1)
            {
                var o = value[0];
                query[queryKey] = string.IsNullOrWhiteSpace(o) ? null : JsonValue.Create(o);
                continue;
            }

            var arr = new JsonArray();
            foreach (var v in value)
            {
                arr.Add(v);
            }

            query[queryKey] = arr;
        }

        input["query"] = query;
    }

    [GeneratedRegex(@"\[\d+\]")]
    private static partial Regex ArrayIndex();

    /// <summary>
    ///     Reports once per route and removed key set that the response guard had to strip request data - the
    ///     pipeline author should shape the result. Names and locations only, never values.
    /// </summary>
    private void LogRemovedOnce(HttpRouteOptions route, List<string> removed)
    {
        if (removed.Count == 0)
        {
            return;
        }

        // Array positions are left out of the key: a route returning a varying number of ForEach items must neither
        // log again nor grow the set of remembered keys per request.
        var keys = string.Join(", ", removed.Select(r => ArrayIndex().Replace(r, "[]")).Distinct().Order());
        if (!_reportedRemovals.TryAdd($"{route.Method} {route.Route}|{keys}", 0))
        {
            return;
        }

        logger.LogWarning(
            "Route {Method} {Route} answered with request data that is never returned to the caller; " +
            "removed from the response: {RemovedKeys}. Shape the result, e.g. with Project@1 clear: true",
            route.Method, route.Route, keys);
    }

    /// <summary>
    ///     The message the route reports for a failed execution: the innermost
    ///     <see cref="PipelineExecutionException" /> in the chain - the node's own words - and, when there is none,
    ///     the outermost message with the orchestrator's <c>Error in node '…': </c> prefix chain stripped. Never the
    ///     stack, never the type name.
    /// </summary>
    internal static string ExtractNodeErrorMessage(Exception exception)
    {
        PipelineExecutionException? innermost = null;
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is PipelineExecutionException pipelineException)
            {
                innermost = pipelineException;
            }
        }

        var message = innermost?.Message ?? exception.Message;
        if (exception is DataPipelineException || innermost == null)
        {
            message = StripNodePrefixes(message);
        }

        return string.IsNullOrWhiteSpace(message) ? exception.GetType().Name : message;
    }

    private const string NodePrefixStart = "Error in node '";

    private static string StripNodePrefixes(string message)
    {
        while (message.StartsWith(NodePrefixStart, StringComparison.Ordinal))
        {
            var end = message.IndexOf("': ", NodePrefixStart.Length, StringComparison.Ordinal);
            if (end < 0)
            {
                break;
            }

            message = message[(end + 3)..];
        }

        return message;
    }

    /// <summary>
    ///     The request's <c>Origin</c> when it is one of <see cref="HttpTriggerOptions.AllowedOrigins" />, else
    ///     <c>null</c>: no <c>Origin</c> header, several of them, the opaque origin <c>null</c>, a wildcard or an origin
    ///     that is not configured.
    /// </summary>
    internal string? AllowedOrigin(HttpContext context)
    {
        var allowed = triggerOptions.Value.AllowedOrigins;
        if (allowed.Length == 0)
        {
            return null;
        }

        var origins = context.Request.Headers.Origin;
        if (origins.Count != 1 || NormalizeOrigin(origins[0]) is not { } origin)
        {
            return null;
        }

        foreach (var candidate in allowed)
        {
            if (NormalizeOrigin(candidate) is { } configured &&
                string.Equals(configured, origin, StringComparison.OrdinalIgnoreCase))
            {
                return origins[0];
            }
        }

        return null;
    }

    private static string? NormalizeOrigin(string? origin)
    {
        var trimmed = origin?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed) || trimmed == "*" || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }

    /// <summary>
    ///     Answers a CORS preflight (<c>OPTIONS</c> with <c>Access-Control-Request-Method</c>) of an allowed origin for
    ///     a published route with 204 and the CORS headers. The preflight carries no credential, so it runs no caller
    ///     check and no pipeline; the request that follows is checked as usual.
    /// </summary>
    private bool TryAnswerPreflight(HttpContext context, string lowerPath, string allowedOrigin)
    {
        if (!HttpMethods.IsOptions(context.Request.Method))
        {
            return false;
        }

        var requestedMethod = context.Request.Headers.AccessControlRequestMethod;
        if (requestedMethod.Count != 1 || string.IsNullOrWhiteSpace(requestedMethod[0]) ||
            !_routes.ContainsKey(Key(requestedMethod[0]!, lowerPath)))
        {
            return false;
        }

        context.Response.StatusCode = StatusCodes.Status204NoContent;
        context.Response.Headers.AccessControlAllowOrigin = allowedOrigin;
        context.Response.Headers.AccessControlAllowMethods = requestedMethod[0]!.ToUpperInvariant();
        context.Response.Headers.AccessControlAllowHeaders = CorsAllowedHeaders;
        context.Response.Headers.AccessControlMaxAge = CorsMaxAgeSeconds;
        context.Response.Headers.Vary = "Origin";
        return true;
    }

    private static (string Method, string Uri) Key(string method, string uri) => (method.ToUpperInvariant(), uri);

    private string GetUri(string uri)
    {
        // The route prefix is the adapter's own tenant: routes are a process-level fact of a dedicated adapter.
        return $"/{adapterOptions.Value.DedicatedTenantId?.ToLower()}{uri.ToLower()}";
    }

    /// <summary>
    ///     The media type without its parameters is <c>application/json</c> or carries the structured syntax suffix
    ///     <c>+json</c> (RFC 9110, section 8.3.1; RFC 6839). Compared case-insensitively.
    /// </summary>
    internal static bool IsJsonMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType) ||
            !Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var mediaType) ||
            mediaType.MediaType.Value is not { } value)
        {
            return false;
        }

        return value.Equals(MimeTypes.MimeTypeJson, StringComparison.OrdinalIgnoreCase) ||
               (value.StartsWith("application/", StringComparison.OrdinalIgnoreCase) &&
                value.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseJson(string text, out JsonNode? node)
    {
        try
        {
            node = JsonNode.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            node = null;
            return false;
        }
    }

    private static bool IsTextBasedContentType(string contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        var lowerContentType = contentType.ToLowerInvariant();
        return lowerContentType.Contains("text/") ||
               lowerContentType.Contains("application/json") ||
               lowerContentType.Contains("application/xml") ||
               lowerContentType.Contains("application/javascript") ||
               lowerContentType.Contains("application/x-www-form-urlencoded") ||
               lowerContentType.Contains("+xml") ||
               lowerContentType.Contains("+json");
    }
}
