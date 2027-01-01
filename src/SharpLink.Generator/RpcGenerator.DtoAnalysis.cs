namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private static IEnumerable<string> GetCodecDependencies(GeneratedCodecModel codec)
    {
        if (codec.ElementType is not null)
            yield return codec.ElementType;
        if (codec.KeyType is not null)
            yield return codec.KeyType;
        if (codec.ValueType is not null)
            yield return codec.ValueType;
        foreach (var member in codec.Members)
        {
            if (member.Kind == GeneratedMemberKind.Complex)
                yield return member.TypeName;
        }
    }



    private sealed record DtoAnalysisPassResult(
        ImmutableArray<GeneratedCodecModel> Codecs,
        ImmutableArray<DtoDiagnosticModel> Diagnostics,
        ImmutableArray<GeneratedEnumModel> Enums);

    private sealed partial class DtoAnalysisState
    {
        internal const int MaximumDepth = 64;
        private readonly Compilation _compilation;
        private readonly CancellationToken _cancellationToken;
        private readonly bool _contractMode;
        private readonly bool _applyCodecPolicy;
        private readonly HashSet<string> _allowedAssemblyNames;
        private readonly Dictionary<ITypeSymbol, AdapterRegistration> _adaptersByType =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ITypeSymbol, AdapterRegistration> _adaptersBySelector =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ITypeSymbol, ExplicitBindingCandidate> _assemblyBindings =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ITypeSymbol, CustomCodecRegistration> _customCodecBindings =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<string, GeneratedCodecModel> _models = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (GeneratedEnumModel Model, SpecialType Underlying, string Declaration)>
            _enums = new(StringComparer.Ordinal);
        private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
        private readonly HashSet<string> _diagnosticKeys = new(StringComparer.Ordinal);
        private readonly List<DtoDiagnosticModel> _diagnostics = [];

        public DtoAnalysisState(
            Compilation compilation,
            CancellationToken cancellationToken,
            bool contractMode,
            bool applyCodecPolicy)
            : this(
                compilation,
                cancellationToken,
                contractMode,
                applyCodecPolicy,
                selectorOnlyContractDefault: false)
        {
        }

        public DtoAnalysisPassResult Analyze()
            => AnalyzeDtoCandidates();

        private void Report(
            DtoDiagnosticKind kind,
            ITypeSymbol type,
            string detail,
            Location? location = null)
        {
            var typeName = GetTypeName(type);
            var key = $"{kind}|{typeName}|{detail}";
            if (!_diagnosticKeys.Add(key))
                return;
            _diagnostics.Add(new DtoDiagnosticModel(
                kind,
                typeName,
                detail,
                location ?? type.Locations.FirstOrDefault()));
        }

        private void Report(
            DtoDiagnosticKind kind,
            IAssemblySymbol assembly,
            string detail,
            Location? location = null)
        {
            var key = $"{kind}|{assembly.Identity}|{detail}";
            if (!_diagnosticKeys.Add(key))
                return;
            _diagnostics.Add(new DtoDiagnosticModel(
                kind,
                assembly.Identity.ToString(),
                detail,
                location));
        }

        private static bool HasAttribute(ISymbol symbol, string ns, string name)
            => symbol.GetAttributes().Any(attribute => IsAttribute(attribute, ns, name));



        private static string GetCodecName(string typeName, bool contractMode)
            => "__SharpLinkGeneratedCodec_" + ComputeHash((contractMode ? "contract|" : "standalone|") + typeName).ToString("X16", InvariantCulture);

        private static string GetSchemaId(string typeName, string schema)
            => typeName + ":" + ComputeHash(schema).ToString("X16", InvariantCulture);

        private static ulong ComputeHash(string value)
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            var hash = offset;
            foreach (var character in value)
            {
                hash ^= character;
                hash *= prime;
            }
            return hash;
        }
    }
}
