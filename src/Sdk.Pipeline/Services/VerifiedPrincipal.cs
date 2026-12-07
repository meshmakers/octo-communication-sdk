namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
///     The authenticated caller of a pipeline trigger, verified by the trigger's authorization
///     (e.g. FromHttpRequest@2 bearer validation — AB#4975). Carried through
///     <see cref="ExecutePipelineOptions" /> onto the ETL context so entity-writing nodes can act
///     under the caller's identity (RtCreatedBy stamping, data-level permissions). Deliberately a
///     slim value object without token material: the pipeline data root is echoed in HTTP responses
///     and persistable, so no credential may ever travel with it.
/// </summary>
/// <param name="SubjectId">Subject id ("sub" claim) or null for client-credentials tokens</param>
/// <param name="TenantId">Tenant id claim of the caller, if present</param>
/// <param name="Email">E-mail claim of the caller, if present</param>
/// <param name="Name">Display name claim of the caller, if present</param>
/// <param name="Roles">Role claims of the caller</param>
/// <param name="PreferredChannel">
///     The caller's preferred outbound channel for system-initiated messages (AB#5149), read from the
///     user's identity record by the verified-caller directory. Canonical uppercase channel names —
///     "TEAMS" | "SIGNAL" (extensible) — propagated verbatim; null when the user has no preference or
///     the resolution path carries none (e.g. a bearer-token caller). Routing only: synchronous
///     replies keep using the channel the message came in on.
/// </param>
public sealed record VerifiedPrincipal(
    string? SubjectId,
    string? TenantId,
    string? Email,
    string? Name,
    IReadOnlyList<string> Roles,
    string? PreferredChannel = null)
{
    /// <summary>
    ///     AB#10592: the OAuth client the caller's validated token was issued to (its <c>client_id</c> claim), set by a
    ///     trigger that verified a bearer token. The adapter names the caller by it in the engine's write-guard log lines
    ///     (<c>RtSecurityContext.ClientId</c>), never by the subject. <c>null</c> for callers resolved without a token
    ///     (directory channels) or when the token carries none. Grants nothing. An init-only member, not a constructor
    ///     parameter, so the record's constructor stays binary compatible.
    /// </summary>
    public string? ClientId { get; init; }
}
