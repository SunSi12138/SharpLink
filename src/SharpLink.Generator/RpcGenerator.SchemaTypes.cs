namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private sealed partial class SchemaBuilder
    {
        private enum Wire
        {
            Bool = 1, Int32 = 2, Int64 = 3, Float64 = 4, String = 5, Bytes = 6,
            Struct = 7, Array = 8, Nullable = 9, Arguments = 10,
            Int8 = 11, UInt8 = 12, Int16 = 13, UInt16 = 14, UInt32 = 15, UInt64 = 16,
            Float32 = 17, Enum = 18, Map = 19, Timestamp = 20, Uuid = 21,
            GeneratedStruct = 22, GeneratedClass = 23, GeneratedString = 24,
            GeneratedArray = 25, GeneratedMap = 26, GeneratedNullable = 27,
            DotNetDateTime = 28, DotNetGuid = 29, BuiltInNullable = 30
        }

        private sealed record Field(string Name, int Type, bool Nullable, uint Id = 0, bool LengthDelimited = false, bool Required = false);
        private sealed record Node(
            string Name, Wire Kind, int Element = -1, int Key = -1, bool ElementNullable = false,
            List<Field>? Fields = null, bool Portable = true, int Depth = 1);

        private readonly CancellationToken _cancellation;
        private readonly Dictionary<string, RpcHashValue> _hashes;
        private readonly Dictionary<string, GeneratedCodecModel> _factories;
        private readonly HashSet<string> _referenced;
        private readonly Dictionary<string, SharpPackSidecarModel> _sidecars;
        private readonly List<Node> _types = [];
        private readonly Dictionary<(string Name, bool SharpPack, bool GeneratedNullable), int> _indices = [];
        private readonly List<(int Index, INamedTypeSymbol Type)> _enums = [];
        private int _nesting;

        internal SchemaBuilder(
            DtoGenerationResult generation,
            SharpPackIntegrationAnalysisResult sharpPack,
            CancellationToken cancellation)
        {
            _cancellation = cancellation;
            _hashes = generation.CodecHashes.ToDictionary(static item => item.TypeName,
                static item => new RpcHashValue(item.High, item.Low), StringComparer.Ordinal);
            _referenced = new HashSet<string>(generation.CodecHashes.Where(static item => item.IsReferenced)
                .Select(static item => item.TypeName), StringComparer.Ordinal);
            _factories = new Dictionary<string, GeneratedCodecModel>(StringComparer.Ordinal);
            // A contract-scoped adapter can override the assembly's standalone DTO factory.
            // Only consume the emission plan matching the resolved contract codec identity.
            foreach (var codec in generation.Codecs.Concat(generation.ContractCodecs))
            {
                if (_hashes.TryGetValue(codec.TypeName, out var hash) &&
                    hash.High == codec.CodecHashHigh && hash.Low == codec.CodecHashLow)
                    _factories[codec.TypeName] = codec;
            }
            _sidecars = sharpPack.Sidecars.ToDictionary(static item => item.TypeName, StringComparer.Ordinal);
        }

        private int Add(Node node)
        {
            if (_types.Count >= 512)
                throw new SchemaError("the schema exceeds 512 types");

            var depth = 1;
            var portable = node.Portable && (int)node.Kind is >= 1 and <= 21;
            void Include(int index)
            {
                if (index < 0)
                    return;
                var child = _types[index];
                depth = Math.Max(depth, child.Depth + 1);
                portable &= child.Portable;
            }
            Include(node.Element);
            Include(node.Key);
            if (node.Fields is not null)
            {
                foreach (var field in node.Fields)
                    Include(field.Type);
            }
            // Compute the longest path even when a previously visited child is reused.
            if (depth > 32)
                throw new SchemaError("the schema exceeds 32 levels of type nesting");
            _types.Add(node with { Depth = depth, Portable = portable });
            return _types.Count - 1;
        }

        private int Resolve(ITypeSymbol type, bool sharpPack = false, bool inlineFixed = false)
        {
            _cancellation.ThrowIfCancellationRequested();
            var typeName = GetTypeName(type);
            GeneratedCodecModel? factory = null;
            // Fixed DTO members are written directly under the field tag. A
            // standalone factory for the same CLR type (e.g. UnsafeBlit for
            // Nullable<enum>) applies only where a codec is actually invoked.
            if (!sharpPack && !inlineFixed)
            {
                if (_referenced.Contains(typeName))
                    throw Unsupported(type, "the referenced codec publishes only an opaque identity");
                if (_factories.TryGetValue(typeName, out factory))
                {
                    if (IsSharpPackAdapter(factory))
                        sharpPack = true;
                    else if (factory.Kind is GeneratedCodecKind.Adapter or GeneratedCodecKind.Custom or
                             GeneratedCodecKind.Union or GeneratedCodecKind.UnsafeBlit)
                        throw Unsupported(type, $"the selected {factory.Kind} codec has no portable layout");
                }
            }

            // Reference nullability is a property of the edge. Preserve nested annotations
            // (List<string> vs List<string?>), which the CLR codec identity intentionally erases.
            var name = type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(FullyQualifiedNullableFormat)
                .Replace("global::", "");
            // Validate the selected factory before reusing an inline node. A
            // generated nullable wrapper has distinct framing from a fixed one.
            var key = (name, sharpPack, factory?.Kind == GeneratedCodecKind.Nullable);
            if (_indices.TryGetValue(key, out var existing))
            {
                if (existing < 0)
                    throw Unsupported(type, "recursive schemas are not supported");
                return existing;
            }
            if (++_nesting > 32)
                throw new SchemaError("the schema exceeds 32 levels of type nesting");
            _indices.Add(key, -1);
            var index = Add(Describe(type, name, sharpPack, factory, inlineFixed));
            if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumeration)
                _enums.Add((index, enumeration));
            _indices[key] = index;
            _nesting--;
            return index;
        }

        private Node Describe(ITypeSymbol type, string name, bool sharpPack, GeneratedCodecModel? factory,
            bool inlineFixed)
        {
            Wire? primitive = type.SpecialType switch
            {
                SpecialType.System_Boolean => Wire.Bool,
                SpecialType.System_SByte => Wire.Int8,
                SpecialType.System_Byte => Wire.UInt8,
                SpecialType.System_Int16 => Wire.Int16,
                SpecialType.System_UInt16 => Wire.UInt16,
                SpecialType.System_Int32 => Wire.Int32,
                SpecialType.System_UInt32 => Wire.UInt32,
                SpecialType.System_Int64 => Wire.Int64,
                SpecialType.System_UInt64 => Wire.UInt64,
                SpecialType.System_Single => Wire.Float32,
                SpecialType.System_Double => Wire.Float64,
                SpecialType.System_String => sharpPack ? Wire.String : Wire.GeneratedString,
                SpecialType.System_DateTime => Wire.DotNetDateTime,
                _ when name == "System.Guid" => Wire.DotNetGuid,
                // SharpPack can copy unmanaged fields by layout, bypassing the portable codecs.
                _ when !sharpPack && name == PortableTimestampType => Wire.Timestamp,
                _ when !sharpPack && name == PortableUuidType => Wire.Uuid,
                _ => null
            };
            if (primitive is { } kind)
                return new Node(name, kind, Portable: kind is not (Wire.DotNetDateTime or Wire.DotNetGuid));
            if (type is INamedTypeSymbol { EnumUnderlyingType: { } underlying })
                return new Node(name, Wire.Enum, Resolve(underlying, sharpPack, inlineFixed));

            if (DtoAnalysisState.TryGetCollection(type, out var collection, out var element, out var key, out var value))
            {
                if (collection == GeneratedCodecKind.Nullable)
                {
                    var inner = Resolve(element!, sharpPack, inlineFixed);
                    if (sharpPack && !element!.IsUnmanagedType)
                        throw Unsupported(type, "only aligned scalar SharpPack nullable values are supported");
                    return new Node(name, sharpPack ? Wire.Nullable :
                        factory?.Kind == GeneratedCodecKind.Nullable ? Wire.GeneratedNullable : Wire.BuiltInNullable, inner);
                }
                if (collection == GeneratedCodecKind.Dictionary)
                {
                    if (key!.SpecialType != SpecialType.System_String)
                        throw Unsupported(type, "only string map keys are supported");
                    return new Node(name, sharpPack ? Wire.Map : Wire.GeneratedMap,
                        Resolve(value!, sharpPack), Resolve(key, sharpPack), IsNullablePayload(value!));
                }

                var framed = !sharpPack && factory is not null;
                if (!sharpPack && !framed &&
                    !global::SharpLink.RpcBuiltinCollectionWireCatalog.TryGet(GetTypeName(element!), out _))
                    throw Unsupported(type, "the collection has no resolved wire layout");
                // ImmutableArray<T> uses the absent collection marker for a distinct CLR default value.
                var portable = collection != GeneratedCodecKind.ImmutableArray;
                if (!framed && element!.SpecialType == SpecialType.System_Byte)
                    return new Node(name, Wire.Bytes, Portable: portable);
                return new Node(name, framed ? Wire.GeneratedArray : Wire.Array, Resolve(element!, sharpPack),
                    ElementNullable: IsNullablePayload(element!), Portable: portable);
            }

            if (type is INamedTypeSymbol named)
            {
                if (sharpPack && _sidecars.TryGetValue(GetTypeName(named), out var sidecar))
                    return DescribeSidecar(named, name, sidecar);
                if (sharpPack && HasAttribute(named, "SharpPack", "SharpPackableAttribute"))
                    return DescribeSharpPackObject(named, name);
                if (!sharpPack && factory is { Kind: GeneratedCodecKind.Dto })
                    return DescribeTagged(named, name, factory);
            }
            throw Unsupported(type, "there is no verified schema for the selected wire codec");
        }

        private Node DescribeTagged(INamedTypeSymbol type, string name, GeneratedCodecModel factory)
        {
            var fields = new List<Field>(factory.Members.Length);
            foreach (var member in factory.Members)
            {
                // The factory is shared by Box<string> and Box<string?>. Read
                // the annotation from this construction while keeping the wire plan.
                var (symbol, memberType) = ResolveMember(type, member.Name);
                var inlineFixed = member.Kind is GeneratedMemberKind.Fixed or GeneratedMemberKind.NullableFixed;
                var nullable = DtoAnalysisState.IsNullable(symbol, memberType);
                // Required null rejection is part of CodecHash. One CLR codec cannot
                // enforce opposite policies at two uses of the same constructed DTO.
                var rejectsNull = memberType.IsReferenceType && !nullable;
                if (member.Required && rejectsNull != member.NonNullableReference)
                    RequiredConflict ??= (name + "." + member.Name, rejectsNull);
                fields.Add(new Field(member.Name, Resolve(memberType, inlineFixed: inlineFixed), nullable,
                    member.FieldId, member.Kind == GeneratedMemberKind.Complex, member.Required));
            }
            return new Node(name, factory.IsReferenceType ? Wire.GeneratedClass : Wire.GeneratedStruct, Fields: fields);
        }

        private Node DescribeSidecar(INamedTypeSymbol type, string name, SharpPackSidecarModel sidecar)
        {
            var fields = new List<Field>(sidecar.Members.Length);
            foreach (var member in sidecar.Members)
            {
                var (_, memberType) = ResolveMember(type, member.Name);
                fields.Add(new Field(member.Name, Resolve(memberType, sharpPack: true), IsNullablePayload(memberType)));
            }
            return new Node(name, Wire.Struct, Fields: fields);
        }

        private Node DescribeSharpPackObject(INamedTypeSymbol type, string name)
        {
            // Only ordinary source-generated Object/Sequential metadata has a known member
            // order. Imported metadata can omit private members or change declaration order.
            var attribute = type.GetAttributes().First(static item =>
                IsAttribute(item, "SharpPack", "SharpPackableAttribute"));
            if (type.IsUnmanagedType || type.IsAbstract ||
                type.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
                type.BaseType is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType) } ||
                type.DeclaringSyntaxReferences.Length != 1 ||
                attribute.NamedArguments.Length != 0 ||
                TryGetUnsupportedSharpPackableSetting(attribute, out _) ||
                HasAttribute(type, "SharpPack", "SharpPackUnionAttribute") ||
                HasAttribute(type, "SharpPack", "SharpPackUnionFormatterAttribute") ||
                type.GetMembers().OfType<IMethodSymbol>().Any(static m => GetSharpPackCallbackAttributeName(m) is not null) ||
                type.AllInterfaces.Any(static i => GetSharpPackMetadataName(i.OriginalDefinition) is
                    "SharpPack.ISharpPackable`1" or "SharpPack.ISharpPackFormatterFactory`1" or
                    "SharpPack.ISharpPackContextFormatterFactory`1"))
            {
                throw Unsupported(type, "only local sequential SharpPack objects with a single declaration are supported");
            }

            var members = GetSharpPackGeneratedSerializableMembers(type);
            if (members.Length > 249)
                throw Unsupported(type, "a SharpPack object can contain at most 249 members");
            var fields = new List<Field>(members.Length);
            foreach (var member in members.OrderBy(static m => m.Locations[0].SourceSpan.Start))
            {
                if (HasSharpPackMemberCustomFormatterAttribute(member) ||
                    HasAttribute(member, "SharpPack", "SharpPackOrderAttribute") ||
                    HasAttribute(member, "SharpPack", "SuppressDefaultInitializationAttribute") ||
                    GetMemberType(member) is not { } memberType)
                {
                    throw Unsupported(type, $"member '{member.Name}' requires an unsupported SharpPack layout");
                }
                fields.Add(new Field(member.Name, Resolve(memberType, sharpPack: true), IsNullablePayload(memberType)));
            }
            return new Node(name, Wire.Struct, Fields: fields);
        }

        private static (ISymbol Symbol, ITypeSymbol Type) ResolveMember(INamedTypeSymbol owner, string member)
        {
            var symbol = SharpPackSidecarAnalysis.FindMember(owner, member);
            if (symbol is null || GetMemberType(symbol) is not { } type)
                throw Unsupported(owner, $"member '{member}' could not be resolved");
            return (symbol, type);
        }

        private static SchemaError Unsupported(ITypeSymbol type, string reason)
            => new($"'{RemoveGlobalPrefix(GetTypeName(type))}' cannot be described because {reason}");
    }
}
