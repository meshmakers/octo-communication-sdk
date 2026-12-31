using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     Everything the caller check knows about the caller of a route, handed to the trigger node's execute
///     delegate. Both members are null for a caller without an identity (an anonymous route, or a caller checked by
///     a credential that names nobody, such as the site token).
/// </summary>
/// <remarks>
///     <para>
///         A record rather than two positional parameters on the delegate: the two values are one concept ("who
///         called, and with what credential"), they are always produced together, and two adjacent parameters - a
///         nullable reference type and a <c>string?</c> - invite a silent transposition the compiler cannot catch.
///     </para>
///     <para>
///         <b><see cref="RawAccessToken" /> never reaches the pipeline data.</b> It exists only so a node can act
///         as the caller against another service (delegation / on-behalf-of). The data root is echoed into the HTTP
///         response, persistable and shown in the debugger; the credential header filter of
///         <see cref="HttpRouteService" /> exists for exactly that reason. Never log it either.
///     </para>
/// </remarks>
/// <param name="Principal">
///     The token-free, safe projection of the verified caller, or null when the caller check verified no identity.
/// </param>
/// <param name="RawAccessToken">
///     The raw bearer token the caller presented, or null when the caller check passes none on.
/// </param>
public sealed record TriggerCallerContext(VerifiedPrincipal? Principal, string? RawAccessToken)
{
    /// <summary>A caller without an identity: no verified principal and no credential.</summary>
    public static readonly TriggerCallerContext Anonymous = new(null, null);

    /// <summary>
    ///     Cancelled when the caller has gone. Set by the route service. Meant for a start that still waits for its turn; a
    ///     run that has begun goes on.
    /// </summary>
    public CancellationToken RequestAborted { get; init; }
}
