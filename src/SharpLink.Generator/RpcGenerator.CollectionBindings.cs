namespace SharpLink.Generator;

// A codec is registered once per CLR type. An edge into that codec can carry a
// different annotation at every level, including through a generic DTO.
internal sealed record CollectionBinding(
    string DisplayType, bool RejectNull, EquatableArray<string> Children, EquatableArray<uint> NonNullFields);

public partial class RpcGenerator
{
    private sealed partial class DtoAnalysisState
    {
        private readonly HashSet<ITypeSymbol> _annotatedRoots = new(SymbolEqualityComparer.IncludeNullability);

        internal static (ImmutableArray<GeneratedCodecModel> Global, ImmutableArray<GeneratedCodecModel> Contract)
            AnalyzeCollectionBindings(DtoAnalysisState standalone, DtoAnalysisState contracts,
                ImmutableArray<GeneratedCodecModel> global, ImmutableArray<GeneratedCodecModel> contract)
        {
            var codecs = global.Concat(contract)
                .Where(static c => c.Kind is GeneratedCodecKind.Dto or GeneratedCodecKind.Array or
                    GeneratedCodecKind.List or GeneratedCodecKind.Dictionary or GeneratedCodecKind.Memory or
                    GeneratedCodecKind.ReadOnlyMemory or GeneratedCodecKind.ImmutableArray or GeneratedCodecKind.Nullable)
                .GroupBy(static c => c.TypeName, StringComparer.Ordinal)
                .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
            if (codecs.Count == 0)
                return (global, contract);

            var uses = new Dictionary<string, SortedDictionary<string, CollectionBinding>>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in standalone._annotatedRoots.Concat(contracts._annotatedRoots))
                VisitUse(root);

            // Do not add dispatch or checks to graphs with only value types or
            // exclusively nullable elements. Include all uses of each affected codec.
            var affected = new HashSet<string>(uses.Where(static pair => pair.Value.Values.Any(static u => u.RejectNull || u.NonNullFields.Length != 0))
                .Select(static pair => pair.Key), StringComparer.Ordinal);
            ExpandAffected();
            return (Bind(global), Bind(contract));

            void ExpandAffected()
            {
                bool changed;
                do
                {
                    changed = false;
                    foreach (var codec in codecs.Values)
                        if (!affected.Contains(codec.TypeName) && GetCodecDependencies(codec).Any(affected.Contains))
                            changed |= affected.Add(codec.TypeName);
                } while (changed);
            }

            ImmutableArray<GeneratedCodecModel> Bind(ImmutableArray<GeneratedCodecModel> source)
                => source.Select(c => affected.Contains(c.TypeName) && uses.TryGetValue(c.TypeName, out var bindings)
                    && codecs[c.TypeName].Kind == c.Kind
                    ? c with { CollectionBindings = bindings.Values.ToImmutableArray() } : c).ToImmutableArray();

            string VisitUse(ITypeSymbol type)
            {
                contracts._cancellationToken.ThrowIfCancellationRequested();
                var display = type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(FullyQualifiedNullableFormat);
                if (!seen.Add(display) || !codecs.TryGetValue(GetTypeName(type), out var codec))
                    return display;
                var children = ImmutableArray.CreateBuilder<string>();
                var rejectNull = false;
                var nonNullFields = ImmutableArray.CreateBuilder<uint>();
                if (TryGetCollection(type, out _, out var element, out var key, out var value))
                {
                    if (key is not null)
                        children.Add(VisitUse(key));
                    var item = element ?? value!;
                    rejectNull = item.IsReferenceType && !IsNullablePayload(item);
                    children.Add(VisitUse(item));
                }
                else if (type is INamedTypeSymbol named)
                {
                    foreach (var member in codec.Members)
                    {
                        // A contract policy can promote a scalar to a child codec.
                        // Use its position in the full, field-ID ordered DTO.
                        var symbol = SharpPackSidecarAnalysis.FindMember(named, member.Name)!;
                        var memberType = GetMemberType(symbol);
                        // Required rejection belongs to the CLR codec. Optional fields
                        // inherit their policy from the closed use (Box<string> vs Box<string?>).
                        if (member.Required ? member.NonNullableReference : IsNonNullableReference(symbol, memberType))
                            nonNullFields.Add(member.FieldId);
                        children.Add(member.Kind == GeneratedMemberKind.Complex ? VisitUse(memberType) : string.Empty);
                    }
                }
                if (!uses.TryGetValue(codec.TypeName, out var entries))
                    uses.Add(codec.TypeName, entries = new(StringComparer.Ordinal));
                entries.Add(display, new CollectionBinding(display, rejectNull, children.ToImmutable(), nonNullFields.ToImmutable()));
                return display;
            }
        }
    }

    // Bind once when constructing a proxy, stub or containing DTO. Reuse the
    // provider's resolved children and preserve the owner's snapshot pool.
    private static void AppendBindingCache(StringBuilder sb, string typeName, string codecName, IReadOnlyDictionary<string, string> concreteTypes)
    {
        if (concreteTypes is ConcreteCodecTypes map && map.Bindings.TryGetValue(typeName, out var uses))
            sb.AppendLine($"        __bindings = new {codecName}?[{uses.Length * 2}];");
    }

    private readonly record struct BindingChild(
        string Type, string Field, int Slot, string? BindingType = null, string? DeclaredType = null);

    private static void AppendCollectionBindingConstructor(
        StringBuilder sb, string typeName, string codecName, IReadOnlyDictionary<string, string> concreteTypes,
        BindingChild[] children, bool dto)
    {
        if (concreteTypes is not ConcreteCodecTypes map || !map.Bindings.TryGetValue(typeName, out var uses))
            return;
        var strict = Enumerable.Range(0, uses.Length).Where(i => uses[i].RejectNull).ToArray();
        if (strict.Length > 0)
            sb.AppendLine("    private readonly SharpLinkErrorCode? __nullError;");
        // A shared child may occur along many paths. Cache the finite set of
        // views on the owning codec so a diamond graph stays linear in size.
        sb.AppendLine($"    private readonly {codecName}?[] __bindings;");
        sb.AppendLine($"    internal {codecName} Bind(int binding, SharpLinkErrorCode error)");
        sb.AppendLine("    {");
        sb.AppendLine("        ref var slot = ref __bindings[binding * 2 + (error == SharpLinkErrorCode.Internal ? 1 : 0)];");
        sb.AppendLine("        if (global::System.Threading.Volatile.Read(ref slot) is { } cached)");
        sb.AppendLine("            return cached;");
        sb.AppendLine($"        var bound = new {codecName}(this, binding, error);");
        sb.AppendLine("        return global::System.Threading.Interlocked.CompareExchange(ref slot, bound, null) ?? bound;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    private {codecName}({codecName} source, int binding, SharpLinkErrorCode error)");
        sb.AppendLine("    {");
        sb.AppendLine("        __bindings = source.__bindings;");
        if (strict.Length > 0)
            sb.AppendLine($"        __nullError = binding is {string.Join(" or ", strict)} ? error : null;");
        if (dto)
        {
            foreach (var field in uses.SelectMany(static use => use.NonNullFields).Distinct())
            {
                var bindings = Enumerable.Range(0, uses.Length).Where(i => uses[i].NonNullFields.Contains(field));
                sb.AppendLine($"        __nullError_{field} = binding is {string.Join(" or ", bindings)} ? error : null;");
            }
            sb.AppendLine("        __snapshotPool = source.__snapshotPool;");
            sb.AppendLine("        __canExactSize = source.__canExactSize;");
        }
        for (var index = 0; index < children.Length; index++)
        {
            var (type, field, slot, bindingType, declaredType) = children[index];
            var source = $"source.{field}";
            if (map.Bindings.TryGetValue(type, out var nested))
            {
                var ordinals = Enumerable.Range(0, nested.Length)
                    .ToDictionary(i => nested[i].DisplayType, StringComparer.Ordinal);
                var cases = uses.Select(use => ordinals[use.Children[slot]]).ToArray();
                var selector = cases.All(item => item == cases[0]) ? cases[0].ToString(InvariantCulture) :
                    "binding switch { " + string.Join(", ", cases.Select((item, i) => $"{i} => {item}")) + ", _ => throw new ArgumentOutOfRangeException(nameof(binding)) }";
                var codec = map[type];
                source = bindingType is null || bindingType == type
                    ? $"{source}.Bind({selector}, error)"
                    : $"(IRpcCodec<{bindingType}>)(object)(({codec})(object){source}).Bind({selector}, error)";
            }
            sb.AppendLine($"        {field} = {source};");
            if (dto)
                sb.AppendLine($"        __sizedCodec_{index} = (object){field} as IRpcSizedCodec<{declaredType}>;");
        }
        sb.AppendLine("    }");
        sb.AppendLine();
    }
}
