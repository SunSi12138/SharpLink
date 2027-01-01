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
            foreach (var symbol in _schemaContracts.OrderBy(static type => GetTypeName(type), StringComparer.Ordinal))
            {
                if (!InheritsIService(symbol) || HasInvalidRpcMethod(symbol)) continue;
                var contract = BindFinalCodecSelections(CreateInterfaceModel(symbol), generation)!;
                var index = 0;
                SchemaBuilder? builder = null;
                foreach (var member in GetContractMethods(symbol))
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var method = contract.Methods[index++];
                    try
                    {
                        builder ??= new SchemaBuilder(generation, integration, _cancellationToken);
                        shapes.Add(builder.DescribeShape(contract.Hash, method, member));
                    }
                    catch (SchemaError)
                    {
                        // Opaque codecs still bind by their binary identity. Discovery
                        // reports its normal diagnostic for unsupported declarations.
                        builder = null;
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
