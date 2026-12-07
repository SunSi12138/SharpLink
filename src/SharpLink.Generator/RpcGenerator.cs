namespace SharpLink.Generator;

/// <summary>
/// Generates SharpLink RPC proxies, stubs, DTO codecs, and assembly manifests and reports
/// compile-time contract diagnostics.
/// </summary>
[Generator]
public sealed partial class RpcGenerator : IIncrementalGenerator
{
    private static readonly CultureInfo InvariantCulture = CultureInfo.InvariantCulture;
    private static readonly SymbolDisplayFormat FullyQualifiedNullableFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private static readonly string ExecutingGeneratorVersion =
        typeof(RpcGenerator).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    private const string RpcContractAttributeMetadataName = "SharpLink.Sdk.RpcContractAttribute";
    private const string RpcServiceAttributeMetadataName = "SharpLink.Sdk.RpcServiceAttribute";
    private const string ClusterContractAssemblyAttributeMetadataName =
        "SharpLink.Sdk.SharpLinkClusterContractAssemblyAttribute";

    /// <summary>Registers the incremental analysis and source-emission pipelines.</summary>
    /// <param name="context">The Roslyn initialization context for this generator instance.</param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var interfaces = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetInterfaceModelOrNull(attributeContext, ct))
            .Where(m => m != null);

        var generatedCodecs = context.CompilationProvider.Select(static (compilation, ct) =>
                AnalyzeGeneratedCodecsWithPolicyOwnership(compilation, ct))
            .WithComparer(DtoGenerationResultComparer.Instance);
        var sharpPackIntegration = context.CompilationProvider.Select(static (compilation, ct) =>
            AnalyzeSharpPackIntegration(compilation, ct));
        var boundInterfaces = interfaces
            .Combine(generatedCodecs)
            .Select(static (value, _) => BindFinalCodecSelections(value.Left, value.Right))
            .Where(static model => model is not null);

        var services = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcServiceAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (attributeContext, ct) => GetServiceModelOrNull(attributeContext, ct))
            .Where(m => m != null);
        var unions = context.SyntaxProvider.ForAttributeWithMetadataName(
                "SharpLink.Sdk.RpcUnionCaseAttribute",
                static (node, _) => node is TypeDeclarationSyntax,
                static (attributeContext, ct) => GetUnionModelOrNull(attributeContext, ct))
            .Where(static model => model is not null);
        var serviceDiagnostics = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcServiceAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (attributeContext, ct) => GetRpcServiceDiagnosticOrNull(attributeContext, ct))
            .Where(static diagnostic => diagnostic is not null);
        var staticRouteConflicts = context.CompilationProvider.Select(static (compilation, ct) =>
            AnalyzeStaticRouteConflicts(compilation, ct));
        var clusterRoutes = context.CompilationProvider.Select(static (compilation, ct) =>
            AnalyzeClusterRoutes(compilation, ct));
        var referencedManifestBootstraps = context.CompilationProvider.Select(static (compilation, ct) =>
            AnalyzeReferencedManifestBootstraps(compilation, ct));

        var invalidMethods = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetInvalidRpcMethods(attributeContext, ct))
            .Where(x => x.Length > 0);
        var invalidCancellationTokenMethods = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetInvalidCancellationTokenMethods(attributeContext, ct))
            .Where(x => x.Length > 0);
        var invalidControlParameterOrderMethods = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetInvalidControlParameterOrderMethods(attributeContext, ct))
            .Where(x => x.Length > 0);
        var invalidStreamCountMethods = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetInvalidStreamCountMethods(attributeContext, ct))
            .Where(x => x.Length > 0);
        var nonCancellableRpcMethods = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetNonCancellableRpcMethods(attributeContext, ct))
            .Where(x => x.Length > 0);
        var streamingWithoutCancellationMethods = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetStreamingWithoutCancellationMethods(attributeContext, ct))
            .Where(x => x.Length > 0);
        var conflictingCancellationContractMethods = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetConflictingCancellationContractMethods(attributeContext, ct))
            .Where(x => x.Length > 0);
        var invalidGenericUsage = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetInvalidGenericUsage(attributeContext, ct))
            .Where(x => x.Length > 0);
        var invalidRpcContractInheritance = context.SyntaxProvider.ForAttributeWithMetadataName(
                RpcContractAttributeMetadataName,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributeContext, ct) => GetRpcContractDiagnosticOrNull(attributeContext, ct))
            .Where(static x => x is not null);

        context.RegisterSourceOutput(invalidMethods, static (spc, methods) =>
        {
            foreach (var method in methods)
            {
                var descriptor = method.Kind switch
                {
                    InvalidRpcMethodKind.Timeout => InvalidTimeoutRule,
                    InvalidRpcMethodKind.ByReference => ByReferenceRpcSignatureRule,
                    InvalidRpcMethodKind.Static => StaticRpcMethodRule,
                    InvalidRpcMethodKind.ContractMember => UnsupportedContractMemberRule,
                    InvalidRpcMethodKind.OnewayReturn => InvalidOnewayReturnRule,
                    InvalidRpcMethodKind.InheritedSignatureConflict => ConflictingInheritedRpcSignatureRule,
                    _ => InvalidReturnTypeRule
                };
                var diagnostic = Diagnostic.Create(
                    descriptor,
                    method.Location,
                    method.MethodName,
                    method.Detail);
                spc.ReportDiagnostic(diagnostic);
            }
        });
        context.RegisterSourceOutput(invalidCancellationTokenMethods, static (spc, methods) =>
        {
            foreach (var method in methods)
            {
                var diagnostic = Diagnostic.Create(
                    MultipleCancellationTokensRule,
                    method.Location,
                    method.MethodName);
                spc.ReportDiagnostic(diagnostic);
            }
        });
        context.RegisterSourceOutput(invalidControlParameterOrderMethods, static (spc, methods) =>
        {
            foreach (var method in methods)
                spc.ReportDiagnostic(Diagnostic.Create(ControlParameterOrderRule, method.Location, method.MethodName));
        });
        context.RegisterSourceOutput(invalidStreamCountMethods, static (spc, methods) =>
        {
            foreach (var method in methods)
            {
                var diagnostic = Diagnostic.Create(
                    StreamParameterCountRule,
                    method.Location,
                    method.MethodName,
                    method.StreamParameterCount);
                spc.ReportDiagnostic(diagnostic);
            }
        });
        context.RegisterSourceOutput(nonCancellableRpcMethods, static (spc, methods) =>
        {
            foreach (var method in methods)
                spc.ReportDiagnostic(Diagnostic.Create(MissingCancellationTokenRule, method.Location, method.MethodName));
        });
        context.RegisterSourceOutput(streamingWithoutCancellationMethods, static (spc, methods) =>
        {
            foreach (var method in methods)
                spc.ReportDiagnostic(Diagnostic.Create(
                    StreamingMissingCancellationTokenRule,
                    method.Location,
                    method.MethodName));
        });
        context.RegisterSourceOutput(conflictingCancellationContractMethods, static (spc, methods) =>
        {
            foreach (var method in methods)
                spc.ReportDiagnostic(Diagnostic.Create(
                    ConflictingCancellationContractRule,
                    method.Location,
                    method.MethodName));
        });
        context.RegisterSourceOutput(invalidGenericUsage, static (spc, models) =>
        {
            foreach (var model in models)
            {
                var diagnostic = Diagnostic.Create(
                    GenericUsageInRpcRule,
                    model.Location,
                    model.SymbolName,
                    model.TypeName);
                spc.ReportDiagnostic(diagnostic);
            }
        });
        context.RegisterSourceOutput(invalidRpcContractInheritance, static (spc, model) =>
        {
            var descriptor = model!.Value.Kind == RpcContractDiagnosticKind.Accessibility
                ? RpcContractAccessibilityRule
                : RpcContractMustInheritIServiceRule;
            var diagnostic = Diagnostic.Create(
                descriptor,
                model.Value.Location,
                model.Value.InterfaceName);
            spc.ReportDiagnostic(diagnostic);
        });

        context.RegisterSourceOutput(serviceDiagnostics, static (spc, diagnostic) =>
        {
            var value = diagnostic!.Value;
            var descriptor = value.Kind switch
            {
                RpcServiceDiagnosticKind.MissingContract => RpcServiceMissingContractRule,
                RpcServiceDiagnosticKind.MultipleContracts => RpcServiceMultipleContractsRule,
                RpcServiceDiagnosticKind.InvalidType => RpcServiceTypeRule,
                RpcServiceDiagnosticKind.InvalidConstructor => RpcServiceConstructorRule,
                _ => RpcServiceLifetimeRule
            };
            spc.ReportDiagnostic(Diagnostic.Create(
                descriptor,
                value.Location,
                value.ServiceName,
                value.Detail));
        });

        context.RegisterSourceOutput(staticRouteConflicts, static (spc, conflicts) =>
        {
            foreach (var conflict in conflicts)
            {
                var descriptor = conflict.Kind switch
                {
                    StaticRouteConflictKind.Method => StaticMethodConflictRule,
                    StaticRouteConflictKind.Service => StaticServiceConflictRule,
                    _ => StaticContractConflictRule
                };
                spc.ReportDiagnostic(Diagnostic.Create(
                    descriptor,
                    conflict.Location,
                    conflict.Name,
                    conflict.Id,
                    conflict.ExistingFingerprint,
                    conflict.IncomingFingerprint));
            }
        });

        context.RegisterSourceOutput(clusterRoutes, static (spc, analysis) =>
        {
            foreach (var diagnostic in analysis.Diagnostics)
                spc.ReportDiagnostic(Diagnostic.Create(diagnostic.Rule, diagnostic.Location, diagnostic.Arguments));

            if (!analysis.Routes.IsDefaultOrEmpty)
            {
                spc.AddSource(
                    "SharpLink.GeneratedClusterRouteManifest.g.cs",
                    SourceText.From(GenerateClusterRouteManifest(analysis.Routes), Encoding.UTF8));
            }
        });

        context.RegisterSourceOutput(referencedManifestBootstraps, static (spc, manifests) =>
        {
            var code = GenerateReferencedManifestBootstrap(manifests);
            if (!string.IsNullOrEmpty(code))
            {
                spc.AddSource(
                    "SharpLink.GeneratedReferencedAssemblyBootstrap.g.cs",
                    SourceText.From(code, Encoding.UTF8));
            }
        });

        var singleStreamReceipt = context.CompilationProvider.Select(static (compilation, _) =>
            SupportsSingleStreamReceipt(compilation));
        context.RegisterSourceOutput(boundInterfaces.Combine(generatedCodecs).Combine(singleStreamReceipt), static (spc, value) =>
        {
            var model = value.Left.Left!;
            var codecs = value.Left.Right;
            var concreteCodecTypes = CreateConcreteCodecTypeMap(codecs.Codecs, codecs.ContractCodecs);
            var proxyHelpers = GenerateProxyHelpers(model, concreteCodecTypes, value.Right);
            if (!string.IsNullOrEmpty(proxyHelpers))
                spc.AddSource(GetProxyHintName(model), SourceText.From(proxyHelpers, Encoding.UTF8));
        });

        context.RegisterSourceOutput(generatedCodecs, static (spc, result) =>
        {
            foreach (var diagnostic in result.Diagnostics)
            {
                var descriptor = diagnostic.Kind switch
                {
                    DtoDiagnosticKind.Cycle => CyclicDtoGraphRule,
                    DtoDiagnosticKind.MemberIdCollision => DuplicateDtoMemberIdRule,
                    DtoDiagnosticKind.Constructor => DtoConstructionRule,
                    DtoDiagnosticKind.Depth => DtoDepthRule,
                    DtoDiagnosticKind.AdapterRegistrationInvalid => InvalidAdapterRegistrationRule,
                    DtoDiagnosticKind.AdapterTypeInvalid => InvalidAdapterTypeRule,
                    DtoDiagnosticKind.SelectorConflict => SelectorAdapterConflictRule,
                    DtoDiagnosticKind.AdapterSelectionConflict => AdapterSelectionConflictRule,
                    DtoDiagnosticKind.AdapterBindingInvalid => InvalidAdapterBindingRule,
                    DtoDiagnosticKind.AdapterTargetInvalid => InvalidAdapterTargetRule,
                    DtoDiagnosticKind.AdapterIdentityConflict => AdapterIdentityConflictRule,
                    DtoDiagnosticKind.BuiltinAdapterOverride => BuiltinAdapterOverrideRule,
                    DtoDiagnosticKind.CustomCodecBindingInvalid => InvalidCustomCodecBindingRule,
                    DtoDiagnosticKind.CustomCodecTargetInvalid => InvalidCustomCodecTargetRule,
                    DtoDiagnosticKind.CustomCodecTypeInvalid => InvalidCustomCodecTypeRule,
                    DtoDiagnosticKind.CustomCodecIdentityInvalid => InvalidCustomCodecIdentityRule,
                    DtoDiagnosticKind.CustomCodecSelectionConflict => CustomCodecSelectionConflictRule,
                    DtoDiagnosticKind.BuiltinCustomCodecOverride => BuiltinCustomCodecOverrideRule,
                    _ => UnsupportedGeneratedDtoRule
                };
                spc.ReportDiagnostic(Diagnostic.Create(
                    descriptor,
                    diagnostic.Location,
                    diagnostic.TypeName,
                    diagnostic.Detail));
            }

            foreach (var diagnostic in result.UnsafeBlitAutoLayoutDiagnostics)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    ImplicitUnsafeBlitAutoLayoutRule,
                    diagnostic.Location,
                    diagnostic.PayloadType,
                    diagnostic.TypeName,
                    diagnostic.FieldPath));
            }

            if (!result.Codecs.IsDefaultOrEmpty || !result.ContractCodecs.IsDefaultOrEmpty)
            {
                spc.AddSource(
                    "SharpLink.GeneratedCodecs.g.cs",
                    SourceText.From(GenerateCodecs(result.Codecs, result.ContractCodecs, result.DtoAnalysis), Encoding.UTF8));
            }

        });

        context.RegisterSourceOutput(sharpPackIntegration, static (spc, result) =>
        {
            foreach (var diagnostic in result.Diagnostics)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    UnsupportedSharpPackPayloadRule,
                    diagnostic.Location,
                    diagnostic.TypeName,
                    diagnostic.Detail));
            }

            if (!result.HasBindings)
                return;

            spc.AddSource(
                "SharpLink.SharpPackIntegration.g.cs",
                SourceText.From(GenerateSharpPackIntegration(result), Encoding.UTF8));
        });

        var manifest = boundInterfaces.Collect().Combine(services.Collect()).Combine(generatedCodecs);
        context.RegisterSourceOutput(manifest, static (spc, value) =>
        {
            if (!value.Right.Diagnostics.IsDefaultOrEmpty)
                return;

            var interfaces = value.Left.Left;
            var services = value.Left.Right;
            var codecs = value.Right.Codecs;
            var contractCodecs = value.Right.ContractCodecs;
            var codecHashes = value.Right.CodecHashes;
            var contracts = GetContractModels(interfaces);
            var serviceModels = GetServiceModels(services);

            var code = GenerateAssemblyManifest(
                interfaces,
                services,
                codecs,
                contractCodecs,
                codecHashes,
                value.Right.ReferencedCodecHashes,
                value.Right.AssemblyLogicalIdentity);
            if (!string.IsNullOrEmpty(code))
            {
                var manifestTypeName = GetManifestTypeName(contracts, serviceModels, codecs, contractCodecs);
                spc.AddSource(
                    "SharpLink.GeneratedAssemblyManifest.g.cs",
                    SourceText.From(code, Encoding.UTF8));

                var concreteCodecTypes = CreateConcreteCodecTypeMap(value.Right.Codecs, value.Right.ContractCodecs);
                foreach (var contract in contracts)
                {
                    var proxy = GenerateProxy(manifestTypeName, contract, concreteCodecTypes);
                    spc.AddSource(
                        GetProxyArtifactHintName(contract),
                        SourceText.From(proxy, Encoding.UTF8));

                    var stub = GenerateStub(manifestTypeName, contract, concreteCodecTypes);
                    spc.AddSource(
                        GetStubHintName(contract),
                        SourceText.From(stub, Encoding.UTF8));
                }
            }
        });

        var contractManifestModels = interfaces.Collect()
            .Combine(services.Collect())
            .Combine(generatedCodecs)
            .Combine(unions.Collect())
            .Select(static (value, _) => new ContractManifestModels(
                value.Left.Left.Left,
                value.Left.Left.Right,
                GetContractManifestCodecs(value.Left.Right),
                value.Left.Right.CodecHashes,
                value.Left.Right.Enums,
                value.Right));
        var contractManifestOptions = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) => GetContractManifestOptions(provider));
        var contractManifestAnalysis = contractManifestModels
            .Combine(context.AdditionalTextsProvider.Collect())
            .Combine(contractManifestOptions)
            .Select(static (value, ct) => AnalyzeContractManifest(
                value.Left.Left.Interfaces,
                value.Left.Left.Services,
                value.Left.Left.Codecs,
                value.Left.Left.CodecHashes,
                value.Left.Left.Enums,
                value.Left.Left.Unions,
                value.Left.Right,
                value.Right,
                ct))
            .WithTrackingName("SharpLink.ContractManifestAnalysis");
        context.RegisterSourceOutput(contractManifestAnalysis, static (spc, analysis) =>
        {
            foreach (var item in analysis.Diagnostics)
            {
                var descriptor = item.Kind switch
                {
                    ContractCompatibilityKind.BaselineInvalid => ContractBaselineInvalidRule,
                    ContractCompatibilityKind.BaselineVersion => ContractBaselineVersionRule,
                    ContractCompatibilityKind.ContractId => ContractIdCompatibilityRule,
                    ContractCompatibilityKind.MethodId => MethodIdCompatibilityRule,
                    ContractCompatibilityKind.MemberId => MemberIdCompatibilityRule,
                    ContractCompatibilityKind.CallShape => CallShapeCompatibilityRule,
                    ContractCompatibilityKind.WireType => WireTypeCompatibilityRule,
                    ContractCompatibilityKind.Required => RequiredMemberCompatibilityRule,
                    ContractCompatibilityKind.EnumUnderlyingType => EnumCompatibilityRule,
                    ContractCompatibilityKind.UnionTag => UnionTagCompatibilityRule,
                    ContractCompatibilityKind.UnionDeclaration => InvalidUnionCaseRule,
                    ContractCompatibilityKind.MethodRemoved => MethodRemovedCompatibilityRule,
                    ContractCompatibilityKind.ContractRemoved => ContractRemovedCompatibilityRule,
                    ContractCompatibilityKind.ServiceRouteRemoved => ServiceRouteRemovedCompatibilityRule,
                    _ => throw new InvalidOperationException("Unknown contract compatibility diagnostic kind.")
                };
                spc.ReportDiagnostic(Diagnostic.Create(
                    descriptor,
                    item.Location,
                    item.Item,
                    item.Detail,
                    item.Fix));
            }
            try
            {
                WriteContractManifest(analysis.OutputPath, analysis.Json);
            }
            catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    ContractManifestOutputRule,
                    Location.None,
                    analysis.OutputPath,
                    exception.Message));
            }
            spc.AddSource(
                "SharpLink.ContractManifest.g.cs",
                SourceText.From(GenerateContractManifestSource(analysis.Json), Encoding.UTF8));
        });
    }

    // A public type name alone is not an opt-in: old and mixed package sets
    // keep generating the repeatably observable Task bridge.
    private static bool SupportsSingleStreamReceipt(Compilation compilation)
    {
        const string abstractions = "SharpLink.Abstractions.";
        var helper = compilation.GetTypeByMetadataName(abstractions + "RpcGeneratedClientStream");
        var sink = compilation.GetTypeByMetadataName(abstractions + "IRpcClientStreamSink");
        var codec = compilation.GetTypeByMetadataName(abstractions + "IRpcCodec`1");
        var enumerable = compilation.GetTypeByMetadataName("System.Collections.Generic.IAsyncEnumerable`1");
        var token = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
        var receipt = compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask");
        var eq = SymbolEqualityComparer.Default;
        if (helper is not { IsStatic: true, DeclaredAccessibility: Accessibility.Public } ||
            sink is null || codec is null || enumerable is null || token is null || receipt is null ||
            !eq.Equals(helper.ContainingAssembly, sink.ContainingAssembly))
            return false;

        foreach (var member in helper.GetMembers("SendSingleAsync"))
        {
            if (member is not IMethodSymbol
                {
                    IsStatic: true, DeclaredAccessibility: Accessibility.Public, Arity: 1,
                    ReturnsByRef: false, ReturnsByRefReadonly: false
                } method ||
                method.Parameters.Length != 5 || !eq.Equals(method.ReturnType, receipt))
                continue;

            var item = method.TypeParameters[0];
            var parameters = method.Parameters;
            if (item.HasConstructorConstraint || item.HasNotNullConstraint || item.HasReferenceTypeConstraint ||
                item.HasUnmanagedTypeConstraint || item.HasValueTypeConstraint || item.ConstraintTypes.Length != 0 ||
                parameters.Any(static parameter => parameter.RefKind != RefKind.None))
                continue;

            if (eq.Equals(parameters[0].Type, sink) &&
                parameters[1].Type.SpecialType == SpecialType.System_Int64 &&
                eq.Equals(parameters[2].Type, enumerable.Construct(item)) &&
                eq.Equals(parameters[3].Type, codec.Construct(item)) &&
                eq.Equals(parameters[4].Type, token))
                return true;
        }
        return false;
    }
}
