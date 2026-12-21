using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     A small local store of an adapter that keeps entries across restarts of the adapter process.
///     Entries live in named areas; an area holds at most one entry per key.
/// </summary>
/// <remarks>
///     <para>
///         The store belongs to the adapter process, not to a tenant: every pipeline of the process sees the same
///         areas. Use it in a dedicated (edge) adapter. All areas share one file, so one <see cref="PutMany" />
///         commits writes to several areas in one transaction.
///     </para>
///     <para>
///         A failed write throws; it is never logged and swallowed. A full disk is such a failure. A write that
///         returned without an exception is committed; the implementation documents what that means on disk.
///     </para>
///     <para>
///         Nothing is ever deleted by the store itself: an entry stays until <see cref="Confirm" /> removes it, so a
///         reader that crashes between <see cref="Read" /> and its own work reads the entry again after a restart.
///     </para>
///     <para>
///         The storage engine is an implementation detail behind this interface; nodes and adapters use only these
///         members.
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
    ///     Writes every entry of <paramref name="entries" /> in one transaction: either all of them are committed or,
    ///     when the method throws, none. The entries may name different areas.
    /// </summary>
    /// <param name="entries">The entries to write; an empty list writes nothing.</param>
    /// <exception cref="ArgumentException">An area name or a key is invalid; nothing is written.</exception>
    void PutMany(IReadOnlyCollection<DurableEntry> entries);

    /// <summary>
    ///     Reads the entry stored under <paramref name="key" /> in <paramref name="area" />.
    /// </summary>
    /// <param name="area">Name of the area (same rules as for <see cref="Put" />).</param>
    /// <param name="key">Key of the entry.</param>
    /// <param name="value">The stored value; <see langword="null" /> when the entry is missing or holds JSON <c>null</c>.</param>
    /// <returns><see langword="true" /> when the entry exists, <see langword="false" /> when it is missing.</returns>
    /// <exception cref="ArgumentException">The area name or the key is invalid.</exception>
    bool TryGet(string area, string key, out JsonNode? value);

    /// <summary>
    ///     Reads up to <paramref name="maxCount" /> entries of <paramref name="area" /> in the order they were first
    ///     written (replacing an entry keeps its place). Reading removes nothing.
    /// </summary>
    /// <param name="area">Name of the area (same rules as for <see cref="Put" />).</param>
    /// <param name="maxCount">Maximum number of entries, at least 1.</param>
    /// <returns>The entries; an empty list when the area holds none.</returns>
    /// <exception cref="ArgumentException">The area name is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount" /> is less than 1.</exception>
    IReadOnlyList<DurableEntry> Read(string area, int maxCount);

    /// <summary>
    ///     Confirms the entry under <paramref name="key" /> in <paramref name="area" />: it is deleted. This is the only
    ///     way an entry leaves the store.
    /// </summary>
    /// <param name="area">Name of the area (same rules as for <see cref="Put" />).</param>
    /// <param name="key">Key of the entry.</param>
    /// <returns><see langword="true" /> when the entry existed, <see langword="false" /> when it was already gone.</returns>
    /// <exception cref="ArgumentException">The area name or the key is invalid.</exception>
    bool Confirm(string area, string key);

    /// <summary>
    ///     Checks that the store can be written now: it writes and removes a probe entry in an area of its own.
    ///     Throws the same exceptions as a failed write.
    /// </summary>
    void CheckWritable();
}

/// <summary>
///     One entry of an <see cref="IDurableEntryStore" />.
/// </summary>
/// <param name="Area">Name of the area.</param>
/// <param name="Key">Key of the entry.</param>
/// <param name="Value">The stored value; <see langword="null" /> for JSON <c>null</c>.</param>
public sealed record DurableEntry(string Area, string Key, JsonNode? Value);
