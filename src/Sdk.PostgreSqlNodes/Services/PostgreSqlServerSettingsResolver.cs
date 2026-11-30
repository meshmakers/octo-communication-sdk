using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;

namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

/// <summary>
/// Resolves the named global configuration into <see cref="PostgreSqlServerSettings" /> and registers its password as
/// secret.
/// </summary>
internal static class PostgreSqlServerSettingsResolver
{
    /// <summary>
    /// Shape of the serialized configuration entity. Everything is nullable: an attribute without a value arrives as
    /// a present key holding null, and a missing one is reported by name below.
    /// </summary>
    private sealed class ConfigurationEntry
    {
        public string? Host { get; set; }
        public int? Port { get; set; }
        public string? Database { get; set; }
        public string? Username { get; set; }
        public string? Password { get; set; }
        public PostgreSqlTlsMode? TlsMode { get; set; }
    }

    public static PostgreSqlServerSettings Resolve(IGlobalConfiguration globalConfiguration, string name,
        INodeContext nodeContext)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PostgreSqlWriteException("serverConfiguration is not set");
        }

        if (!globalConfiguration.IsDefined(name))
        {
            throw new PostgreSqlWriteException($"server configuration '{name}' is not defined");
        }

        ConfigurationEntry? entry;
        try
        {
            entry = globalConfiguration.GetValue<ConfigurationEntry>(name);
        }
        catch (Exception)
        {
            // The serializer's message is dropped: it describes a document that holds the password.
            throw new PostgreSqlWriteException(
                $"server configuration '{name}' does not have the shape of a PostgreSqlConfiguration");
        }

        // Before anything else can fail: every later log line and error is masked.
        nodeContext.RegisterSecret(entry?.Password);

        var host = Required(entry?.Host, nameof(ConfigurationEntry.Host));

        // One plain host name or address: no list of hosts, no Unix socket and no port inside the name.
        if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            throw Invalid(nameof(ConfigurationEntry.Host));
        }

        // An unset Port attribute is serialized as 0.
        var port = entry!.Port is null or 0 ? PostgreSqlServerSettings.DefaultPort : entry.Port.Value;
        if (port is < 1 or > 65535)
        {
            throw Invalid(nameof(ConfigurationEntry.Port));
        }

        if (entry.TlsMode is not { } tlsMode || !Enum.IsDefined(tlsMode))
        {
            throw Invalid(nameof(ConfigurationEntry.TlsMode));
        }

        return new PostgreSqlServerSettings
        {
            Host = host,
            Port = port,
            Database = Required(entry.Database, nameof(ConfigurationEntry.Database)),
            Username = Required(entry.Username, nameof(ConfigurationEntry.Username)),
            Password = Required(entry.Password, nameof(ConfigurationEntry.Password)),
            TlsMode = tlsMode
        };

        string Required(string? value, string property) =>
            string.IsNullOrWhiteSpace(value) ? throw Invalid(property) : value;

        PostgreSqlWriteException Invalid(string property) =>
            new($"server configuration '{name}': '{property}' is missing or not valid");
    }
}
