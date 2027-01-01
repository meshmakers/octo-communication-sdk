using System.Collections.Concurrent;
using System.Reflection;
using LiteDB;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;

/// <summary>
///     The LiteDB mapping of the edge buffer: no thread ever gets a mapping that is not complete.
/// </summary>
/// <remarks>
///     LiteDB 5 maps a type on its first use and lets other threads see that mapping before its members are filled in
///     (LiteDB issues #2536 and #2565, fixed only in the 6.0 prereleases). A second thread could therefore store a data
///     point without its data or with a key of the wrong type. Here the types of the buffer are mapped in the initializer
///     of <see cref="Instance" />, which the runtime runs once while every other thread waits for it.
///     The settings are LiteDB's defaults, as in <see cref="BsonMapper.Global" />: files written with that mapper stay
///     readable.
///     <para>
///         The data of a pipeline is converted here and not by LiteDB, because LiteDB gives the field name <c>_type</c> a
///         meaning of its own: a data point with such a text field could not be read back (AB#11916). The documents are
///         the same as LiteDB's.
///     </para>
/// </remarks>
internal sealed class EdgeBufferMapper<T> : BsonMapper
{
    private readonly ConcurrentDictionary<Type, EntityMapper> _lateMappings = new();
    private readonly bool _isInitialized;

    private EdgeBufferMapper() : base(typeNameBinder: new NoTypeNames())
    {
        ResolveMember = EdgeBufferMapping.OnMember;
        RegisterType(EdgeBufferMapping.ToDocument, EdgeBufferMapping.ToData);

        Entity<ChunkMetadata>();
        Entity<DataPoint<T>>();
        // LiteDB also maps the type of the data itself when it reads a data point, unless it is converted above.
        Entity<T>();
        _isInitialized = true;
    }

    public static EdgeBufferMapper<T> Instance { get; } = new();

    /// <summary>
    ///     Called by LiteDB for a type it has no mapping for. After the initializer that is only a class inside the data
    ///     that <typeparamref name="T" /> does not name. It is mapped in a mapper of its own, so it is complete before
    ///     another thread can get it.
    /// </summary>
    protected override EntityMapper BuildAddEntityMapper(Type type)
    {
        return _isInitialized
            ? _lateMappings.GetOrAdd(type, late => new LateMapper().Map(late))
            : base.BuildAddEntityMapper(type);
    }

    private sealed class LateMapper : BsonMapper
    {
        public EntityMapper Map(Type type)
        {
            ResolveMember = EdgeBufferMapping.OnMember;
            return BuildAddEntityMapper(type);
        }
    }
}

internal static class EdgeBufferMapping
{
    /// <summary>Called before a member is added to the mapping of a type. Only for tests, which hold the mapping open.</summary>
    internal static Action<Type, MemberInfo>? BeforeMember { get; set; }

    internal static void OnMember(Type type, MemberInfo member, MemberMapper _) => BeforeMember?.Invoke(type, member);

    internal static BsonValue ToDocument(Dictionary<string, BsonValue> data)
    {
        var document = new BsonDocument();
        foreach (var (name, value) in data)
        {
            document[name] = value ?? BsonValue.Null;
        }

        return document;
    }

    /// <summary>Every field as it is stored; a stored null is read as <c>null</c>, as LiteDB does it.</summary>
    internal static Dictionary<string, BsonValue> ToData(BsonValue document)
    {
        var data = new Dictionary<string, BsonValue>();
        foreach (var (name, value) in document.AsDocument.GetElements())
        {
            data.Add(name, value.IsNull ? null! : value);
        }

        return data;
    }
}

/// <summary>The buffer finds its types without names, so a name in a stored document is never used.</summary>
internal sealed class NoTypeNames : ITypeNameBinder
{
    public string GetName(Type type) => DefaultTypeNameBinder.Instance.GetName(type);

    public Type? GetType(string name) => null;
}
