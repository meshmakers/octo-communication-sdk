using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     The default caller check: every route needs the site token (<see cref="HttpTriggerOptions.SiteToken" />) in the
///     header <see cref="SiteTokenHeader" />, also a route that allows anonymous callers. It works without the
///     identity service, so an adapter can serve its routes while the central services are out of reach.
/// </summary>
/// <remarks>
///     <list type="bullet">
///         <item>No site token configured: every call is refused with 403 (fail closed).</item>
///         <item>Missing, wrong or repeated header: 401.</item>
///         <item>The token is compared in constant time (SHA-256 of both values, fixed-time comparison).</item>
///         <item>The header never reaches the pipeline data, and no principal or token is passed on.</item>
///         <item>A route with required roles is refused when it is published: the site token names no caller.</item>
///     </list>
///     Refusals are logged with method, route and reason only, never with a presented value.
/// </remarks>
public sealed class SiteTokenCallerCheck(
    IOptions<HttpTriggerOptions> options,
    ILogger<SiteTokenCallerCheck> logger) : IHttpRouteCallerCheck
{
    /// <summary>Header that carries the site token to a route.</summary>
    public const string SiteTokenHeader = "X-Octo-Site-Token";

    /// <inheritdoc />
    public void ValidateRoute(HttpRouteOptions route)
    {
        if (route.RequiredRoles.Length > 0)
        {
            throw HttpRouteException.RequiredRolesNotSupportedWithSiteToken(route.Route);
        }
    }

    /// <inheritdoc />
    public Task<TriggerCallerContext?> AuthorizeAsync(HttpContext context, HttpRouteOptions route)
    {
        var method = route.Method.ToString().ToUpperInvariant();
        var configuredToken = options.Value.SiteToken;
        if (string.IsNullOrWhiteSpace(configuredToken))
        {
            logger.LogWarning("Denied {Method} {Route}: no site token configured (Adapter:HttpTrigger:SiteToken)", method,
                route.Route);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.FromResult<TriggerCallerContext?>(null);
        }

        var presented = context.Request.Headers[SiteTokenHeader];
        if (presented.Count != 1 || !SiteTokenMatches(configuredToken, presented[0]))
        {
            var reason = presented.Count == 0 ? "no site token" : "wrong site token";
            logger.LogWarning("Denied {Method} {Route}: {Reason}", method, route.Route, reason);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.FromResult<TriggerCallerContext?>(null);
        }

        logger.LogDebug("Allowed {Method} {Route} with the site token", method, route.Route);
        return Task.FromResult<TriggerCallerContext?>(TriggerCallerContext.Anonymous);
    }

    /// <inheritdoc />
    public bool IsWithheldHeader(string headerName) =>
        string.Equals(headerName, SiteTokenHeader, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Compares a presented site token with the configured one in constant time. Both are hashed first, so the
    ///     time does not depend on the length of either value.
    /// </summary>
    internal static bool SiteTokenMatches(string configuredToken, string? presentedToken)
    {
        if (string.IsNullOrEmpty(presentedToken))
        {
            return false;
        }

        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(configuredToken));
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(presentedToken));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
