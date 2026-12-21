namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     A published route; disposing it removes the route, unless another node published a route on the same method
///     and path since then.
/// </summary>
public sealed class HttpRouteHandle : IDisposable
{
    private readonly IHttpRouteService _routeService;
    private readonly HttpRouteOptions _options;

    internal HttpRouteHandle(IHttpRouteService routeService, HttpRouteOptions options)
    {
        _routeService = routeService;
        _options = options;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _routeService.RemoveRoute(_options);
    }
}
