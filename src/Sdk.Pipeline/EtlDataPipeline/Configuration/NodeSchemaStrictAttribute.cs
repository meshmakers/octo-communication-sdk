namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

/// <summary>
/// Marks a node configuration whose generated JSON schema rejects unknown properties
/// (<c>additionalProperties: false</c> on the node object). Every other node keeps the lenient schema,
/// in which an unknown property is ignored. Only for new nodes: marking a released node would reject
/// definitions that deploy today.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public class NodeSchemaStrictAttribute : Attribute;
