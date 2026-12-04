namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

/// <summary>
/// Requires exactly one of the named configuration properties in the node's schema, so the
/// controller rejects a definition that sets none or several of them at deploy time.
/// </summary>
/// <param name="propertyNames">The C# names of the configuration properties</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public class NodeRequiresExactlyOneOfAttribute(params string[] propertyNames) : Attribute
{
    /// <summary>
    /// The C# names of the configuration properties.
    /// </summary>
    public IReadOnlyList<string> PropertyNames { get; } = propertyNames;
}
