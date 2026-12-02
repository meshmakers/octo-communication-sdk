namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

/// <summary>
/// Keeps <c>additionalProperties: false</c> in the node's schema, so the controller rejects a definition
/// with an unknown property at deploy time. Nodes without it stay lenient.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public class NodeRejectsUnknownPropertiesAttribute : Attribute;
