using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     A small local key-value store of an adapter that keeps entries across restarts of the adapter process.
///     Entries live in named areas; an area holds at most one entry per key.
/// </summary>
/// <remarks>
///     <para>
///         The store belongs to the adapter process, not to a tenant: every pipeline of the process sees the same
///         areas. Use it in a dedicated (edge) adapter.
///     </para>
///     <para>
///         A failed write throws; it is never logged and swallowed. A <see cref="Put" /> that returned without an
///         exception is committed; the LiteDB implementation documents what that means on disk (LiteDB 5.0.21 does
///         not guarantee that a commit is flushed to disk).
///     </para>
/// </remarks>
public interface IDurableEntryStore
{
    /// <summary>
    ///     Writes <paramref name="value" /> under <paramref name="key" /> in <paramref name="area" />, replacing an
    ///     entry with the same key (upsert). A <see langword="null" /> value is stored as JSON <c>null</c>.
    /// </summary>
    /// <param name="area">Name of the area: a letter or underscore, then letters, digits or underscores.</param>
    /// <param name="key">Key of the entry; must not be empty or whitespace.</param>
    /// <param name="value">The value to store.</param>
    /// <exception cref="ArgumentException">The area name or the key is invalid.</exception>
    void Put(string area, string key, JsonNode? value);

    /// <summary>
    ///     Reads the entry stored under <paramref name="key" /> in <paramref name="area" />.
    /// </summary>
    /// <param name="area">Name of the area (same rules as for <see cref="Put" />).</param>
    /// <param name="key">Key of the entry.</param>
    /// <param name="value">The stored value; <see langword="null" /> when the entry is missing or holds JSON <c>null</c>.</param>
    /// <returns><see langword="true" /> when the entry exists, <see langword="false" /> when it is missing.</returns>
    /// <exception cref="ArgumentException">The area name or the key is invalid.</exception>
    bool TryGet(string area, string key, out JsonNode? value);
}
