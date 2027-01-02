using System.IO;
using System.Text.Json;
using Wire = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private static readonly DiagnosticDescriptor InvalidDiscoverableContractRule = new(
        id: "SHARPLINK067",
        title: "Discoverable RPC contract has no supported schema",
        messageFormat: "Cannot generate a schema for '{0}': {1}",
        category: "SharpLink.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor RequiredSchemaConflictRule = new(
        id: "SHARPLINK069",
        title: "Required member null policy conflicts with the generated codec",
        messageFormat: "Schema omitted for '{0}' because required member '{1}' {2} null here but the shared CLR codec {3} it " +
            "(use separate DTO types for different null policies)",
        category: "SharpLink.Generator",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static void RegisterSchemaOutput(
        IncrementalGeneratorInitializationContext context,
        IncrementalValuesProvider<RpcInterfaceModel?> interfaces,
        IncrementalValueProvider<DtoGenerationResult> codecs,
        IncrementalValueProvider<SharpPackIntegrationAnalysisResult> sharpPack)
    {
        var marked = context.SyntaxProvider.ForAttributeWithMetadataName(
            "SharpLink.Abstractions.SharpLinkDiscoverableAttribute",
            static (node, _) => node is InterfaceDeclarationSyntax,
            static (attribute, _) => (INamedTypeSymbol)attribute.TargetSymbol);
        var enabled = context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
            options.GlobalOptions.TryGetValue("build_property.SharpLinkGenerateContractSchemas", out var value) &&
            string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));
        var project = context.SyntaxProvider.ForAttributeWithMetadataName(
            RpcContractAttributeMetadataName,
            static (node, _) => node is InterfaceDeclarationSyntax,
            static (attribute, _) => (INamedTypeSymbol)attribute.TargetSymbol)
            .Combine(enabled).Where(static pair => pair.Right).Select(static (pair, _) => pair.Left);
        var targets = marked.Collect().Combine(project.Collect()).Select(static (pair, _) =>
            pair.Right.IsEmpty ? pair.Left : pair.Left.Concat(pair.Right)
                .GroupBy(static symbol => GetTypeName(symbol), StringComparer.Ordinal)
                .Select(static group => group.First()).ToImmutableArray());
        var schemas = targets.Combine(interfaces.Collect()).Combine(codecs).Combine(sharpPack);
        context.RegisterSourceOutput(schemas, static (spc, value) =>
        {
            var (((symbols, models), generation), integration) = value;
            if (symbols.IsDefaultOrEmpty || !generation.Diagnostics.IsDefaultOrEmpty ||
                !integration.Diagnostics.IsDefaultOrEmpty)
                return;

            var enriched = new List<(string Contract, string Data)>();
            var contracts = GetContractModels(AttachSchemaShapes(models, generation));
            var owner = BuildRpcAssemblyIdentity(generation.AssemblyLogicalIdentity, contracts,
                generation.CodecHashes).AssemblyHash.ToHex();
            var entries = new List<(string Contract, string Data, bool Portable)>();
            foreach (var symbol in symbols.OrderBy(static item => GetTypeName(item), StringComparer.Ordinal))
            {
                spc.CancellationToken.ThrowIfCancellationRequested();
                var contract = contracts.FirstOrDefault(item => item.FullName == GetTypeName(symbol));
                try
                {
                    if (contract is null)
                        throw new SchemaError("the interface must be a valid [RpcContract]");
                    var schema = new SchemaBuilder(generation, integration, spc.CancellationToken);
                    var document = schema.Encode(symbol, contract, owner);
                    if (schema.RequiredConflict is { } conflict)
                    {
                        spc.ReportDiagnostic(Diagnostic.Create(RequiredSchemaConflictRule,
                            symbol.Locations.FirstOrDefault(), symbol.Name, conflict.Member,
                            conflict.RejectsNull ? "rejects" : "accepts",
                            conflict.RejectsNull ? "accepts" : "rejects"));
                        continue;
                    }
                    entries.Add((contract.FullName, document, schema.IsPortable));
                    if (schema.WithEnumMembers is { } detailed)
                        enriched.Add((contract.FullName, detailed));
                }
                catch (SchemaError error)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(InvalidDiscoverableContractRule,
                        symbol.Locations.FirstOrDefault(), symbol.Name, error.Message));
                }
            }

            if (entries.Count == 0)
                return;

            // Extend the existing weakly registered manifest. Its referenced-assembly bootstrap
            // also roots this implementation under NativeAOT, without a second global registry.
            var name = GetManifestTypeName(contracts, [], generation.Codecs, generation.ContractCodecs);
            var source = new StringBuilder();
            source.AppendLine("// <auto-generated/>");
            source.AppendLine("#nullable enable");
            source.AppendLine("namespace SharpLink.Generated;");
            source.AppendLine($"public sealed partial class {name} : global::SharpLink.Abstractions.Generated.ISharpLinkGeneratedSchemaManifest");
            source.AppendLine("{");
            if (enriched.Count != 0)
            {
                source.AppendLine("    global::System.ReadOnlySpan<byte> global::SharpLink.Abstractions.Generated.ISharpLinkGeneratedSchemaManifest.GetSchemaWithEnumMembers(global::System.Type contractType)");
                source.AppendLine("    {");
                foreach (var entry in enriched)
                {
                    var literal = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(entry.Data, quote: true);
                    source.AppendLine($"        if (contractType == typeof({entry.Contract})) return {literal}u8;");
                }
                source.AppendLine("        return ((global::SharpLink.Abstractions.Generated.ISharpLinkGeneratedSchemaManifest)this).GetSchema(contractType);");
                source.AppendLine("    }");
            }
            source.AppendLine("    global::System.ReadOnlySpan<byte> global::SharpLink.Abstractions.Generated.ISharpLinkGeneratedSchemaManifest.GetSchema(global::System.Type contractType)");
            source.AppendLine("    {");
            foreach (var entry in entries)
            {
                var literal = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(entry.Data, quote: true);
                source.AppendLine($"        if (contractType == typeof({entry.Contract})) return {literal}u8;");
            }
            source.AppendLine("        return default;");
            source.AppendLine("    }");
            source.AppendLine("    bool global::SharpLink.Abstractions.Generated.ISharpLinkGeneratedSchemaManifest.IsPortableContract(global::System.Type contractType)");
            source.AppendLine("    {");
            foreach (var entry in entries)
                if (entry.Portable)
                    source.AppendLine($"        if (contractType == typeof({entry.Contract})) return true;");
            source.AppendLine("        return false;");
            source.AppendLine("    }");
            source.AppendLine("}");
            spc.AddSource("SharpLink.GeneratedSchemas.g.cs", SourceText.From(source.ToString(), Encoding.UTF8));
        });
    }

    private sealed class SchemaError(string reason) : Exception(reason) { }

    // The analyzer runs in the compiler process, which must not reference application assemblies
    // or load SharpLink.Schema. Keep the JSON field names and wire codes aligned with its model.
    private sealed partial class SchemaBuilder
    {
        private const int MaximumBytes = 256 * 1024;

        internal bool IsPortable => _types.All(static type => type.Portable);
        internal (string Member, bool RejectsNull)? RequiredConflict { get; private set; }
        internal string? WithEnumMembers { get; private set; }

        internal string Encode(INamedTypeSymbol symbol, RpcInterfaceModel contract, string owner)
        {
            var marker = symbol.GetAttributes().FirstOrDefault(static attribute =>
                IsAttribute(attribute, "SharpLink.Abstractions", "SharpLinkDiscoverableAttribute"));
            var version = marker?.NamedArguments.FirstOrDefault(static pair => pair.Key == "Version").Value.Value as string ?? "";
            if (contract.Methods.Length > 256)
                throw new SchemaError("the schema exceeds 256 methods");
            if (version.Length > MaximumBytes)
                throw new SchemaError("the version exceeds the schema size limit");
            var methods = new Dictionary<string, IMethodSymbol>(StringComparer.Ordinal);
            foreach (var method in GetContractMethods(symbol))
            {
                if (methods.ContainsKey(method.Name))
                    throw new SchemaError($"overloaded method '{method.Name}' is ambiguous for name-based invocation");
                methods.Add(method.Name, method);
            }

            var routes = new List<Route>();
            foreach (var method in contract.Methods.OrderBy(static item => item.Hash))
            {
                _cancellation.ThrowIfCancellationRequested();
                routes.Add(DescribeMethod(method, methods[method.Name]));
            }

            var original = Document(symbol, contract, owner, version, routes, false);
            if (_enums.Count != 0)
            {
                // Preserve the valid legacy document if the optional declarations exceed its budget.
                try { WithEnumMembers = Document(symbol, contract, owner, version, routes, true); }
                catch (SchemaError) { WithEnumMembers = null; }
            }
            return original;
        }

        private string Document(INamedTypeSymbol symbol, RpcInterfaceModel contract, string owner, string version,
            List<Route> routes, bool includeEnumMembers)
        {
            using var stream = new MemoryStream();
            using var json = new Utf8JsonWriter(stream);
            // The discovery entry and contract ID use the complete manifest name.
            // Keep containing types in the scope so joining the two fields reproduces it.
            var fullName = RemoveGlobalPrefix(contract.FullName);
            var separator = fullName.LastIndexOf('.');
            json.WriteStartObject();
            json.WriteString("contractName", fullName.Substring(separator + 1));
            json.WriteString("version", version);
            json.WriteNumber("contractId", contract.Hash);
            if (separator >= 0)
                json.WriteString("namespace", fullName.Substring(0, separator));
            json.WriteString("assemblyName", symbol.ContainingAssembly.Identity.Name);
            json.WriteString("assemblyHash", owner);
            json.WriteStartArray("types");
            foreach (var type in _types)
            {
                json.WriteStartObject();
                json.WriteString("name", type.Name);
                json.WriteNumber("kind", (int)type.Kind);
                if (!type.Portable) json.WriteBoolean("isPortable", false);
                if (type.Element != -1) json.WriteNumber("elementTypeIndex", type.Element);
                if (type.Key != -1) json.WriteNumber("keyTypeIndex", type.Key);
                if (type.ElementNullable) json.WriteBoolean("elementNullable", true);
                if (type.Fields is not null)
                    WriteFields(json, "fields", type.Fields);
                json.WriteEndObject();
                CheckSize(json);
            }
            json.WriteEndArray();
            json.WriteStartArray("methods");
            foreach (var route in routes)
            {
                WriteMethod(json, route);
                CheckSize(json);
            }
            json.WriteEndArray();
            if (includeEnumMembers)
            {
                json.WriteStartArray("enums");
                foreach (var (index, type) in _enums)
                {
                    json.WriteStartObject();
                    json.WriteNumber("typeIndex", index);
                    json.WriteStartArray("members");
                    foreach (var member in type.GetMembers().OfType<IFieldSymbol>()
                        .Where(static field => field.HasConstantValue)
                        .OrderBy(static field => field.Name, StringComparer.Ordinal))
                    {
                        json.WriteStartObject();
                        json.WriteString("name", member.Name);
                        json.WriteString("value", Convert.ToString(member.ConstantValue, System.Globalization.CultureInfo.InvariantCulture));
                        json.WriteEndObject();
                        CheckSize(json);
                    }
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            json.WriteEndObject();
            CheckSize(json);
            json.Flush();
            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        }

        private static void CheckSize(Utf8JsonWriter json)
        {
            if (json.BytesCommitted + json.BytesPending > MaximumBytes)
                throw new SchemaError("the encoded schema exceeds 256 KiB");
        }

        private sealed record Route(
            RpcMethodModel Method, int Request, int Response, int Kind, List<Field> Streams);

        private Route DescribeMethod(RpcMethodModel method, IMethodSymbol symbol)
        {
            var arguments = new List<Field>();
            var streams = new List<Field>();
            for (var i = 0; i < method.Parameters.Length; i++)
            {
                var parameter = method.Parameters[i];
                if (parameter.IsControl)
                    continue;
                var type = symbol.Parameters[i].Type;
                if (parameter.IsStream)
                {
                    var item = ((INamedTypeSymbol)type).TypeArguments[0];
                    streams.Add(new Field(parameter.Name, Resolve(item), parameter.PayloadNullable));
                }
                else
                {
                    arguments.Add(new Field(parameter.Name, Resolve(type), parameter.PayloadNullable,
                        LengthDelimited: !parameter.IsBlittable));
                }
            }

            var request = arguments.Count == 0 ? -1 : Add(new Node(method.Name + ".Arguments",
                Wire.Arguments, Fields: arguments));
            var response = method.IsVoid ? -1 : Resolve(((INamedTypeSymbol)symbol.ReturnType).TypeArguments[0]);
            var kind = method.IsOneWay ? 1 : streams.Count > 1 ? 5 : method.IsStreamReturn
                ? streams.Count == 0 ? 3 : 4
                : streams.Count == 0 ? 0 : 2;
            return new Route(method, request, response, kind, streams);
        }

        private void WriteMethod(Utf8JsonWriter json, Route route)
        {
            var (method, request, response, kind, streams) = route;
            json.WriteStartObject();
            json.WriteString("name", method.Name);
            json.WriteNumber("methodId", method.Hash);
            if (method.SchemaShape is null)
                throw new SchemaError($"method '{method.Name}' has no schema binding");
            json.WriteNumber("signatureHash", BuildMethodHash(method, _hashes).High);
            json.WriteString("codecIdentity", BuildCodecMethodHash(method, _hashes).ToHex());
            json.WriteNumber("requestTypeIndex", request);
            json.WriteNumber("responseTypeIndex", response);
            json.WriteBoolean("isOneWay", method.IsOneWay);
            json.WriteNumber("kind", kind);
            if (method.IsIdempotent) json.WriteBoolean("isIdempotent", true);
            if (streams.Count == 1) json.WriteString("streamParameterName", streams[0].Name);
            if (method.ResponseNullable) json.WriteBoolean("responseNullable", true);
            if (method.HasCancellationToken) json.WriteBoolean("hasCancellationToken", true);
            if (method.HasTimeoutAttribute) json.WriteBoolean("hasTimeoutAttribute", true);
            if (method.TimeoutTicks is { } ticks) json.WriteNumber("timeoutTicks", ticks);
            if (ParameterLayout(route) is { } layout)
                json.WriteString("parameterLayout", layout);
            if (kind == 5 && method.IsStreamReturn) json.WriteBoolean("hasStreamResponse", true);
            if (streams.Count != 0)
                WriteFields(json, "streams", streams);
            json.WriteEndObject();
        }

        private static void WriteFields(Utf8JsonWriter json, string property, List<Field> fields)
        {
            json.WriteStartArray(property);
            for (var slot = 0; slot < fields.Count; slot++)
            {
                var field = fields[slot];
                json.WriteStartObject();
                json.WriteNumber("slot", slot);
                json.WriteString("name", field.Name);
                json.WriteNumber("typeIndex", field.Type);
                if (field.Id != 0) json.WriteNumber("fieldId", field.Id);
                if (field.Nullable) json.WriteBoolean("isNullable", true);
                if (field.LengthDelimited) json.WriteBoolean("isLengthDelimited", true);
                if (field.Required) json.WriteBoolean("isRequired", true);
                json.WriteEndObject();
                CheckSize(json);
            }
            json.WriteEndArray();
        }
    }
}
