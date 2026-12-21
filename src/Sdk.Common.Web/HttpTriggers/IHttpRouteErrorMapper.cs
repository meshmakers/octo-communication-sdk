using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     Turns an exception of a host's own services into the answer of the route, instead of the generic error body
///     (status 500 with <c>errorMessage</c>). The host registers its own before
///     <see cref="HttpTriggerServiceCollectionExtensions.AddHttpRequestTrigger" />; without one every exception gets
///     the generic error body (<see cref="NoHttpRouteErrorMapper" />).
/// </summary>
public interface IHttpRouteErrorMapper
{
    /// <summary>
    ///     The answer for <paramref name="exception" />, written with status 200 as the route's result, or <c>null</c>
    ///     when the exception is not one of the host's: then the generic error body applies.
    /// </summary>
    JsonNode? TryMap(Exception exception);
}

/// <summary>
///     No mapping: every exception gets the generic error body.
/// </summary>
public sealed class NoHttpRouteErrorMapper : IHttpRouteErrorMapper
{
    /// <inheritdoc />
    public JsonNode? TryMap(Exception exception) => null;
}
