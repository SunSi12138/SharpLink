namespace SharpLink.Generator;

public partial class RpcGenerator
{
    // Resolve use-site shapes within the compilation-scoped codec analysis.
    // Persist only immutable values. Roslyn symbols must not invalidate all the
    // proxy and stub projections on every edit to an unrelated syntax tree.
    private sealed partial class DtoAnalysisState
    {
        private readonly HashSet<INamedTypeSymbol> _schemaContracts = new(SymbolEqualityComparer.Default);

        internal ImmutableArray<MethodShape> DescribeMethodShapes(DtoGenerationResult generation)
        {
            if (_schemaContracts.Count == 0 || !generation.Diagnostics.IsDefaultOrEmpty)
                return [];
            var integration = generation.Codecs.Concat(generation.ContractCodecs).Any(IsSharpPackAdapter)
                ? AnalyzeSharpPackIntegration(_compilation, _cancellationToken)
                : SharpPackIntegrationAnalysisResult.Empty;
            var shapes = ImmutableArray.CreateBuilder<MethodShape>();
            var builder = new SchemaBuilder(generation, integration, _cancellationToken, identityOnly: true);
            foreach (var symbol in _schemaContracts.OrderBy(static type => GetTypeName(type), StringComparer.Ordinal))
            {
                if (!InheritsIService(symbol) || HasInvalidRpcMethod(symbol)) continue;
                var contract = BindFinalCodecSelections(CreateInterfaceModel(symbol), generation)!;
                var index = 0;
                foreach (var member in GetContractMethods(symbol))
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var method = contract.Methods[index++];
                    try
                    {
                        shapes.Add(builder.DescribeShape(contract.Hash, method, member));
                    }
                    catch (SchemaError)
                    {
                        // A static-only payload (e.g. decimal) can occur alongside
                        // a generated collection, including inside the same DTO.
                        if (builder.DescribeCollectionPolicy(contract.Hash, method) is { } policy)
                            shapes.Add(policy);
                    }
                }
            }
            return shapes.ToImmutable();
        }
    }

    private static ImmutableArray<RpcInterfaceModel?> AttachSchemaShapes(
        ImmutableArray<RpcInterfaceModel?> interfaces, DtoGenerationResult generation)
    {
        if (generation.SchemaShapes.IsDefaultOrEmpty) return interfaces;
        var shapes = new Dictionary<(long, long), MethodShape>();
        foreach (var shape in generation.SchemaShapes)
            shapes[(shape.Contract, shape.Method)] = shape;
        return interfaces.Select(contract => contract is null ? null : contract with
        {
            Methods = contract.Methods.Select(method =>
                shapes.TryGetValue((contract.Hash, method.Hash), out var shape)
                    ? method with { SchemaShape = shape } : method).ToImmutableArray()
        }).ToImmutableArray();
    }

    private sealed partial class SchemaBuilder
    {
        private readonly Dictionary<(int, bool), string> _typeShapes = [];

        private Dictionary<string, CollectionBinding>? _bindings;
        private readonly Dictionary<string, string> _policies = new(StringComparer.Ordinal);

        internal MethodShape? DescribeCollectionPolicy(long contract, RpcMethodModel method)
        {
            // A failed schema walk may have left unfinished indices. Keep the
            // compilation's final codec lookup tables and discard the partial DAG.
            _types.Clear();
            _indices.Clear();
            _enums.Clear();
            _typeShapes.Clear();
            _nesting = 0;

            _bindings ??= _factories.Values.SelectMany(static codec => codec.CollectionBindings)
                .ToDictionary(static use => use.DisplayType, StringComparer.Ordinal);
            if (_bindings.Count == 0) return null;
            var parts = new List<string>();
            foreach (var parameter in method.Parameters)
            {
                if (parameter.IsControl) continue;
                parts.Add(parameter.IsStream
                    ? Root(parameter.DisplayStreamItemType!, parameter.StreamItemType!)
                    : Root(parameter.DisplayType, parameter.Type));
            }
            if (!method.IsVoid)
                parts.Add(Root(GetResponseType(method), GetResponseCodecLookupType(method)));
            if (parts.All(static part => part.Length == 0)) return null;
            parts.Insert(0, "static-collection-policy/v1");
            var digest = Hashing.GetSemanticHash(parts.ToArray()).ToHex();
            return new MethodShape(contract, method.Hash, digest, digest);

            string Root(string display, string type) => Policy(CollectionBindingName(display, type));

            // Bind only enforced null checks. Neither the local binding ordinal
            // nor a nullable sibling introduced by another method is semantic.
            string Policy(string display)
            {
                if (_policies.TryGetValue(display, out var known)) return known;
                if (!_bindings.TryGetValue(display, out var use)) return "";
                var children = use.Children.Select(Policy).ToList();
                if (!use.RejectNull && children.All(static part => part.Length == 0))
                    return _policies[display] = "";
                children.Insert(0, use.RejectNull ? "1" : "0");
                return _policies[display] = Hashing.GetSemanticHash(children.ToArray()).ToHex();
            }
        }

        internal MethodShape DescribeShape(long contract, RpcMethodModel method, IMethodSymbol symbol)
        {
            var route = DescribeMethod(method, symbol);
            return new MethodShape(contract, method.Hash, Describe(route, false), Describe(route, true));
        }

        private string Describe(Route route, bool wire)
        {
            var method = route.Method;
            var parts = RpcSchemaShape.BeginMethod(method.Hash, method.Name, route.Kind, method.IsOneWay,
                method.IsIdempotent, route.Streams.Count == 1 ? route.Streams[0].Name : null,
                method.HasCancellationToken, method.HasTimeoutAttribute, method.TimeoutTicks, ParameterLayout(route),
                route.Kind == 5 && method.IsStreamReturn, method.ResponseNullable,
                TypeShape(route.Request, wire), TypeShape(route.Response, wire));
            AddFields(parts, route.Streams, wire);
            return Hashing.GetSemanticHash(parts.ToArray()).ToHex();
        }

        private static string? ParameterLayout(Route route) =>
            route.Streams.Count == 0 || route.Request < 0 ? null :
            new string(route.Method.Parameters.Where(static p => !p.IsControl)
                .Select(static p => p.IsStream ? 's' : 'v').ToArray());

        private string TypeShape(int index, bool wire)
        {
            if (index < 0) return "";
            if (_typeShapes.TryGetValue((index, wire), out var shape)) return shape;
            var type = _types[index];
            var parts = RpcSchemaShape.BeginType(type.Name, (int)type.Kind, type.Portable, type.ElementNullable,
                TypeShape(type.Element, wire), TypeShape(type.Key, wire));
            AddFields(parts, type.Fields, wire);
            return _typeShapes[(index, wire)] = Hashing.GetSemanticHash(parts.ToArray()).ToHex();
        }

        private void AddFields(List<string> parts, List<Field>? fields, bool wire)
        {
            if (fields is null) return;
            for (var slot = 0; slot < fields.Count; slot++)
            {
                var field = fields[slot];
                RpcSchemaShape.AddField(parts, slot, field.Name, TypeShape(field.Type, wire), field.Id,
                    field.Nullable, field.LengthDelimited, field.Required, wire);
            }
        }
    }
}
