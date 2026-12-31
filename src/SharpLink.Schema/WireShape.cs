using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.Schema;

/// <summary>
/// Physical encoding facts for a validated node of a contract's type graph.
/// The owning field or method determines whether the node itself accepts null.
/// </summary>
public readonly struct WireShape
{
    /// <summary>Gets the descriptor with ordered fields, references and element nullability.</summary>
    public SchemaTypeDescriptor Descriptor { get; }

    /// <summary>Gets the numeric layout code scoped to the manifest's schema format.</summary>
    public int LayoutId => (SharpLinkGeneratedManifestVersions.Schema << 8) | (byte)Descriptor.Kind;

    /// <summary>Gets the encoded scalar width, or zero for a non-scalar.</summary>
    public int ScalarBytes { get; }

    /// <summary>Gets the nullable marker width, including alignment padding.</summary>
    public int MarkerBytes { get; }

    /// <summary>Gets the zero bytes required after an absent nullable marker.</summary>
    public int AbsentPayloadBytes { get; }

    /// <summary>Gets whether a nullable Boolean uses 0, 1 and 255 in a single byte.</summary>
    public bool IsTriStateBoolean { get; }

    /// <summary>Gets whether each collection element and key has its own length prefix.</summary>
    public bool FramesItems => Descriptor.Kind is K.GeneratedArray or K.GeneratedMap;

    /// <summary>Gets a lower bound on the bytes occupied by each array item or key/value pair.</summary>
    public int MinimumItemBytes { get; }

    /// <summary>Gets whether the absent collection marker encodes a default immutable array.</summary>
    public bool IsImmutableArray { get; }

    /// <summary>Gets whether this local node is allowed by the portable profile. Children are checked independently.</summary>
    public bool IsPortable => Descriptor.IsPortable && Descriptor.Kind is >= K.Bool and <= K.Uuid && !IsImmutableArray;

    /// <summary>Resolves the layout from the validated physical type table, without loading CLR application types.</summary>
    public static WireShape Get(SharpLinkContractSchema schema, int index)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.Types is not SharpLinkSchemaCodec.ValidatedTypeTable)
            SharpLinkSchemaValidator.ValidateGraph(schema, SharpLinkSchemaValidator.Defaults);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)schema.Types.Count);
        return new WireShape(schema.Types, index);
    }

    internal WireShape(IReadOnlyList<SchemaTypeDescriptor> types, int index)
    {
        var type = Descriptor = types[index];
        ScalarBytes = SharpLinkSchemaValidator.FixedSize(types, index);
        IsImmutableArray = types is SharpLinkSchemaCodec.ValidatedTypeTable validated
            ? validated.IsImmutableArray(index) : ImmutableArraySchema.Matches(types, type);

        if (type.Kind is K.Nullable or K.GeneratedNullable or K.BuiltInNullable)
        {
            var size = SharpLinkSchemaValidator.FixedSize(types, type.ElementTypeIndex);
            IsTriStateBoolean = type.Kind == K.BuiltInNullable && types[type.ElementTypeIndex].Kind == K.Bool;
            MarkerBytes = type.Kind == K.Nullable ? Alignment(size) : 1;
            AbsentPayloadBytes = type.Kind == K.GeneratedNullable || IsTriStateBoolean ? 0 : size;
        }
        if (type.Kind is K.Array or K.GeneratedArray or K.Map or K.GeneratedMap)
        {
            var prefix = type.Kind is K.GeneratedArray or K.GeneratedMap ? sizeof(int) : 0;
            var key = type.KeyTypeIndex >= 0 ? prefix + sizeof(int) : 0;
            MinimumItemBytes = prefix + key + MinimumBytes(types, type.ElementTypeIndex);
        }
    }

    // The 16-byte Guid slot uses four-byte alignment.
    private static int Alignment(int size) => size == 16 ? 4 : size;

    private static int MinimumBytes(IReadOnlyList<SchemaTypeDescriptor> types, int index)
    {
        var size = SharpLinkSchemaValidator.FixedSize(types, index);
        if (size != 0) return size;
        var type = types[index];
        if (type.Kind is K.Nullable or K.BuiltInNullable)
        {
            var payload = SharpLinkSchemaValidator.FixedSize(types, type.ElementTypeIndex);
            if (type.Kind == K.Nullable) return payload + Alignment(payload);
            return types[type.ElementTypeIndex].Kind == K.Bool ? 1 : payload + 1;
        }
        return type.Kind is K.Array or K.Map or K.Bytes or K.String or K.GeneratedString ? sizeof(int) : 1;
    }
}
