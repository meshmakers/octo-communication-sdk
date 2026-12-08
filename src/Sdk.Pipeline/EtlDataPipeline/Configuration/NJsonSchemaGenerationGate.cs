using NJsonSchema;
using NJsonSchema.Generation;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

/// <summary>
/// The only way the SDK generates a JSON schema from a .NET type. Every call runs under one process-wide lock.
/// </summary>
/// <remarks>
/// <para>
/// NJsonSchema reads the XML documentation of the type through Namotion.Reflection. Namotion.Reflection 3.5.0 keeps
/// the XML docs of an assembly in a static cache and resolves <c>&lt;inheritdoc /&gt;</c> by editing the cached
/// <c>XElement</c> in place (<c>XNode.ReplaceWith</c>) without a lock. Two schema generations at the same time, for
/// example two <see cref="NodeSchemaRegistry"/> instances in one process, corrupt that node list, and
/// <c>XContainer.RemoveNode</c> then loops forever at full CPU, or a node schema silently loses its descriptions. Test
/// runs hung on it, and the mesh adapter generates schemas at run time too.
/// </para>
/// <para>
/// The lock is static, not per registry: the shared state is static. Do not call <c>JsonSchema.FromType</c> or a
/// <c>JsonSchemaGenerator</c> anywhere else in the SDK; go through <see cref="FromType"/>. Generation is rare (once
/// per registry and process), so serializing it costs nothing at steady state.
/// </para>
/// </remarks>
internal static class NJsonSchemaGenerationGate
{
    private static readonly Lock Gate = new();

    /// <summary>
    /// Generates the JSON schema of <paramref name="type"/> with <c>JsonSchema.FromType</c> under the process-wide
    /// schema generation lock.
    /// </summary>
    public static JsonSchema FromType(Type type, JsonSchemaGeneratorSettings settings)
    {
        lock (Gate)
        {
            return JsonSchema.FromType(type, settings);
        }
    }
}
