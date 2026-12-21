using Microsoft.AspNetCore.Http;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     The route table of the HTTP triggers of an adapter: trigger nodes publish routes, the
///     <see cref="DynamicRouteMiddleware" /> answers requests on them.
/// </summary>
public interface IHttpRouteService
{
    /// <summary>
    ///     Publishes a route. Throws <see cref="HttpRouteException" /> when the route already exists or the caller
    ///     check refuses it (<see cref="IHttpRouteCallerCheck.ValidateRoute" />).
    /// </summary>
    HttpRouteHandle CreateRoute(HttpRouteOptions options);

    /// <summary>Removes a route; a route that does not exist is ignored.</summary>
    void RemoveRoute(HttpMethod method, string uri);

    /// <summary>
    ///     Removes the route only while it is still the one published with <paramref name="options" />; a route
    ///     another node published on the same method and path since then stays. Returns whether it was removed.
    /// </summary>
    bool RemoveRoute(HttpRouteOptions options);

    /// <summary>
    ///     Answers the request when its path is a published route. Returns <c>false</c> when no route has the path,
    ///     so the next middleware handles it.
    /// </summary>
    Task<bool> SendRequestAsync(HttpContext context);
}
