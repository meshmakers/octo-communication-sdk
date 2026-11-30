namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

/// <summary>
/// Transport encryption of a PostgreSQL connection; the values are those of the CK enum
/// <c>System.Communication/PostgreSqlTlsMode</c>.
/// </summary>
public enum PostgreSqlTlsMode
{
    /// <summary>TLS is required, certificate chain and host name are verified. An unset attribute reads as this.</summary>
    VerifyFull = 0,

    /// <summary>TLS is required, the server certificate is not verified.</summary>
    Require = 1,

    /// <summary>No TLS.</summary>
    Disable = 2
}

/// <summary>
/// Validated connection settings of a PostgreSQL server
/// </summary>
public sealed record PostgreSqlServerSettings
{
    /// <summary>Port used when the configuration sets none.</summary>
    public const int DefaultPort = 5432;

    /// <summary>Host name or address</summary>
    public required string Host { get; init; }

    /// <summary>TCP port</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>Database name</summary>
    public required string Database { get; init; }

    /// <summary>User name</summary>
    public required string Username { get; init; }

    /// <summary>Password</summary>
    public required string Password { get; init; }

    /// <summary>Transport encryption</summary>
    public required PostgreSqlTlsMode TlsMode { get; init; }

    /// <summary>
    /// Redacted on purpose: a record prints every property, the password included.
    /// </summary>
    public override string ToString()
    {
        return $"PostgreSqlServerSettings {{ Host = {Host}, Port = {Port}, Database = {Database}, " +
               $"Username = {Username}, Password = <redacted>, TlsMode = {TlsMode} }}";
    }
}
