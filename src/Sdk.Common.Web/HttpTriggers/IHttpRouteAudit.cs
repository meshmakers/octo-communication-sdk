namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     Records what happens on the routes of HTTP triggers. The host registers its own audit before
///     <see cref="HttpTriggerServiceCollectionExtensions.AddHttpRequestTrigger" />; without one the
///     <see cref="LogOnlyHttpRouteAudit" /> writes log lines.
/// </summary>
/// <remarks>
///     The arguments carry route, method, status and duration only - by design no request body, header, token or
///     query value can reach an audit.
/// </remarks>
public interface IHttpRouteAudit
{
    /// <summary>A trigger published a route for a pipeline of <paramref name="tenantId" />.</summary>
    Task RouteRegisteredAsync(string tenantId, HttpRouteOptions route);

    /// <summary>A request on a published route was answered, also when the caller check refused it.</summary>
    Task RequestCompletedAsync(HttpRouteAuditEntry entry);
}

/// <summary>
///     One answered request on a route.
/// </summary>
/// <param name="Route">The route as published, e.g. <c>/v1/items</c> (never the request path or its query)</param>
/// <param name="Method">The HTTP method of the route, upper case</param>
/// <param name="StatusCode">The status code of the answer</param>
/// <param name="Duration">Time from the start of the caller check to the end of the answer</param>
public sealed record HttpRouteAuditEntry(string Route, string Method, int StatusCode, TimeSpan Duration);
