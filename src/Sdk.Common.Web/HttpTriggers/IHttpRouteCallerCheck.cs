using Microsoft.AspNetCore.Http;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     Decides who may call a route of an HTTP trigger. The host registers its own check before
///     <see cref="HttpTriggerServiceCollectionExtensions.AddHttpRequestTrigger" />; without one the
///     <see cref="SiteTokenCallerCheck" /> is used, which refuses every route while no site token is configured.
/// </summary>
public interface IHttpRouteCallerCheck
{
    /// <summary>
    ///     Called when a route is published. Throws <see cref="HttpRouteException" /> for a route the check cannot
    ///     protect, so the pipeline fails to start with a reason instead of serving a route that refuses every call.
    /// </summary>
    void ValidateRoute(HttpRouteOptions route);

    /// <summary>
    ///     Checks the caller of a request on <paramref name="route" />. Returns the caller on success; returns
    ///     <c>null</c> after it has answered the request (status code and headers) when the caller is refused.
    /// </summary>
    Task<TriggerCallerContext?> AuthorizeAsync(HttpContext context, HttpRouteOptions route);

    /// <summary>
    ///     Whether a request header is a credential of this check that never reaches the pipeline data, also not on a
    ///     route that receives the credential headers.
    /// </summary>
    bool IsWithheldHeader(string headerName);
}
