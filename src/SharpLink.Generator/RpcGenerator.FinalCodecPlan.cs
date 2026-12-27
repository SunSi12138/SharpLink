namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private sealed partial class DtoAnalysisState
    {
        private static readonly FinalUnsafeBlitAbiPlan UnsafeBlitAbi =
            new("little-endian", 8, "v3");

        private readonly HashSet<string> _inlineNullableEnums = new(StringComparer.Ordinal);

        internal bool HasInlineNullableEnum(string typeName) => _inlineNullableEnums.Contains(typeName);

        internal GeneratedCodecHashModel GetInlineEnumDeclarationHash(string typeName)
        {
            // A direct field may already own the runtime plan for this type. Hash the
            // inline declaration separately so it cannot replace that factory identity.
            var declarations = new Dictionary<string, FinalCodecPlan>(StringComparer.Ordinal);
            AddEnumDeclarationPlans(declarations, typeName);
            var graph = new FinalCodecGraph(declarations, ImmutableArray<string>.Empty);
            return BuildFinalCodecHashes(graph).Single(hash => hash.TypeName == typeName);
        }

        private void AddEnumDeclarationPlans(Dictionary<string, FinalCodecPlan> plans, string typeName)
        {
            var (model, underlying, declaration) = _enums[typeName];
            if (!plans.ContainsKey(model.UnderlyingType))
            {
                if (!TryGetFrameworkScalarSemantic(_compilation.GetSpecialType(underlying), out var semantic))
                    throw new InvalidOperationException($"Invalid enum underlying type '{model.UnderlyingType}'.");
                plans.Add(model.UnderlyingType,
                    new FinalPrimitiveCodecPlan(model.UnderlyingType, "framework", semantic));
            }
            plans.Add(typeName, new FinalEnumCodecPlan(typeName, model.UnderlyingType, declaration));
        }

        internal FinalCodecGraph ResolveFinalCodecGraph(
            bool includeSerializable,
            bool includeContracts)
        {
            var roots = new Dictionary<string, ITypeSymbol>(StringComparer.Ordinal);
            CollectCurrentAssemblyRoots(
                _compilation.Assembly.GlobalNamespace,
                roots,
                includeSerializable,
                includeContracts);

            var plans = new Dictionary<string, FinalCodecPlan>(StringComparer.Ordinal);
            var resolving = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in roots.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                if (!_failed.Contains(pair.Key))
                    ResolveFinalCodecPlan(pair.Value, plans, resolving);
            }

            // Enum declaration semantics can be required by generated metadata even when the
            // enclosing runtime Codec is a raw physical plan such as UnsafeBlit<Nullable<TEnum>>.
            // Materialize those reached enum nodes here so every downstream consumer observes the
            // same complete final graph without consulting Roslyn again.
            foreach (var typeName in _enums.Keys.OrderBy(static name => name, StringComparer.Ordinal))
            {
                if (_failed.Contains(typeName) || plans.ContainsKey(typeName))
                    continue;
                // An unused generic argument or inline nullable field cannot by itself
                // select a runtime adapter for the underlying enum.
                if (!TryResolveReachableType(typeName, out var type) ||
                    (HasInlineNullableEnum(typeName) && HasCodecPolicyCandidate(type)))
                {
                    AddEnumDeclarationPlans(plans, typeName);
                    continue;
                }
                if (type is not INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
                {
                    throw new InvalidOperationException(
                        $"Final RPC Codec graph cannot resolve reached enum metadata for '{typeName}'.");
                }
                ResolveFinalCodecPlan(enumType, plans, resolving);
            }

            return new FinalCodecGraph(
                plans,
                roots.Keys.Where(type => !_failed.Contains(type))
                    .OrderBy(static type => type, StringComparer.Ordinal)
                    .ToImmutableArray());
        }
    }
}
