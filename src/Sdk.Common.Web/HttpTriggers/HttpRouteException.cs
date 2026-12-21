using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     A route of an HTTP trigger cannot be published.
/// </summary>
public class HttpRouteException : PipelineExecutionException
{
    /// <inheritdoc />
    public HttpRouteException()
    {
    }

    /// <inheritdoc />
    public HttpRouteException(string message) : base(message)
    {
    }

    /// <inheritdoc />
    public HttpRouteException(string message, Exception inner) : base(message, inner)
    {
    }

    internal static HttpRouteException RouteAlreadyExists(string uri)
    {
        return new HttpRouteException($"Route '{uri}' already exists");
    }

    internal static HttpRouteException RequiredRolesNotSupportedWithSiteToken(string uri)
    {
        return new HttpRouteException(
            $"Route '{uri}' requires roles, which the site token check cannot verify: the site token names no " +
            "caller and carries no roles. Remove requiredRoles from the trigger; the site token protects the route.");
    }
}
