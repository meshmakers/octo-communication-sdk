using System.Text.Json.Nodes;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     A route a trigger node publishes through <see cref="IHttpRouteService" />.
/// </summary>
/// <param name="route">Path of the route below the adapter's tenant prefix, e.g. <c>/v1/items</c></param>
/// <param name="method">HTTP method of the route</param>
/// <param name="executeFunc">Runs the pipeline with the request data and the caller</param>
/// <param name="allowAnonymous">Whether the route accepts callers without a verified identity</param>
/// <param name="requiredRoles">Roles of which the caller needs one; empty accepts any verified caller</param>
/// <param name="receivesCredentialHeaders">Whether the pipeline gets to see the credential headers</param>
/// <param name="parsesJsonMediaTypes">Whether JSON media types with parameters or a <c>+json</c> suffix are parsed</param>
public class HttpRouteOptions(
    string route,
    HttpMethod method,
    Func<JsonNode, TriggerCallerContext, Task<JsonNode?>> executeFunc,
    bool allowAnonymous,
    string[] requiredRoles,
    bool receivesCredentialHeaders = false,
    bool parsesJsonMediaTypes = false)
{
    /// <summary>Path of the route below the adapter's tenant prefix.</summary>
    public string Route { get; } = route;

    /// <summary>HTTP method of the route.</summary>
    public HttpMethod Method { get; } = method;

    /// <summary>
    ///     Invoked with the request data and the caller context. The caller context carries the raw access token,
    ///     which is deliberately kept out of the pipeline data - see <see cref="TriggerCallerContext" />.
    /// </summary>
    public Func<JsonNode, TriggerCallerContext, Task<JsonNode?>> ExecuteFunc { get; } = executeFunc;

    /// <summary>Whether the route accepts callers without a verified identity.</summary>
    public bool AllowAnonymous { get; } = allowAnonymous;

    /// <summary>Roles of which the caller needs one; empty accepts any verified caller.</summary>
    public string[] RequiredRoles { get; } = requiredRoles;

    /// <summary>
    ///     Independent of <see cref="AllowAnonymous" />: that one decides whether the caller must authenticate, this
    ///     one whether the pipeline gets to see the credential headers.
    /// </summary>
    public bool ReceivesCredentialHeaders { get; } = receivesCredentialHeaders;

    /// <summary>
    ///     <c>false</c> (released trigger versions): only a Content-Type of exactly <c>application/json</c> is parsed;
    ///     with parameters (<c>; charset=utf-8</c>) or a <c>+json</c> suffix the body arrives as text. <c>true</c>:
    ///     the media type is compared without its parameters (RFC 9110, section 8.3.1), so
    ///     <c>application/json; charset=utf-8</c> and <c>application/*+json</c> are parsed as well.
    /// </summary>
    public bool ParsesJsonMediaTypes { get; } = parsesJsonMediaTypes;
}
