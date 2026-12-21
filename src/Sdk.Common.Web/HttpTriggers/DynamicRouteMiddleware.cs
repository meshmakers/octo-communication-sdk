using Microsoft.AspNetCore.Http;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     Hands every request to <see cref="IHttpRouteService" />; a request on no published route goes to the next
///     middleware.
/// </summary>
internal class DynamicRouteMiddleware(RequestDelegate next, IHttpRouteService httpRouteService)
{
    public async Task Invoke(HttpContext context)
    {
        if (await httpRouteService.SendRequestAsync(context))
        {
            return;
        }

        await next(context);
    }
}
