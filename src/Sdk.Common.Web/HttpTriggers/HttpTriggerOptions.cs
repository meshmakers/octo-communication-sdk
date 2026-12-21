namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     Settings of the HTTP trigger of an adapter host, bound from the configuration section
///     <see cref="SectionName" /> (environment variables <c>OCTO_ADAPTER__HTTPTRIGGER__SITETOKEN</c> and
///     <c>OCTO_ADAPTER__HTTPTRIGGER__ALLOWEDORIGINS__0</c>, <c>__1</c>, ...).
/// </summary>
public class HttpTriggerOptions
{
    /// <summary>Configuration section of these settings.</summary>
    public const string SectionName = "Adapter:HttpTrigger";

    /// <summary>
    ///     The site token: the credential every caller of a route sends in the header
    ///     <see cref="SiteTokenCallerCheck.SiteTokenHeader" /> when the host uses the default
    ///     <see cref="SiteTokenCallerCheck" /> (an adapter that runs without the identity service). Without a value every
    ///     route is refused (fail closed). Keep it in a secret, never in a file of a repository.
    /// </summary>
    public string? SiteToken { get; set; }

    /// <summary>
    ///     Origins (<c>scheme://host[:port]</c>) whose browser pages may call the routes (CORS), for example a kiosk page
    ///     served from another local port. Compared exactly, without regard to case and a trailing slash; a wildcard
    ///     (<c>*</c>) is not supported and matches nothing. Empty (the default): no origin is allowed, a browser page
    ///     of another origin cannot read an answer.
    /// </summary>
    public string[] AllowedOrigins { get; set; } = [];
}
