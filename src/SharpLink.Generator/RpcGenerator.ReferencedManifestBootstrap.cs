namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private const string GeneratedAssemblyManifestAttributeMetadataName =
        "SharpLink.Abstractions.Generated.SharpLinkGeneratedAssemblyManifestAttribute";

    private const string LegacyAssemblyManifestAttributeMetadataName =
        "SharpLink.Abstractions.SharpLinkGeneratedAssemblyManifestAttribute";

    private static readonly DiagnosticDescriptor LegacyGeneratedAssemblyRule = new(
        id: "SHARPLINK068",
        title: "Referenced assembly uses a legacy SharpLink generated ABI",
        messageFormat: "Assembly '{0}' uses an incompatible SharpLink generated ABI. Rebuild/regenerate the referenced assembly with the SharpLink 5 SDK (API 7, Protocol 4).",
        category: "SharpLink.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private sealed record ReferencedManifestAnalysis(
        EquatableArray<ReferencedManifestBootstrapModel> Manifests, EquatableArray<string> LegacyAssemblies);

    private static INamedTypeSymbol? GetCurrentManifestType(AttributeData attribute, IAssemblySymbol owner)
    {
        if (attribute.AttributeClass?.ToDisplayString() != GeneratedAssemblyManifestAttributeMetadataName ||
            attribute.ConstructorArguments.Length != 6 ||
            attribute.ConstructorArguments[0].Value is not INamedTypeSymbol manifestType ||
            attribute.ConstructorArguments[1].Value is not GeneratedManifestApi ||
            attribute.ConstructorArguments[2].Value is not GeneratedProtocolVersion ||
            attribute.ConstructorArguments[3].Value is not string generatorVersion ||
            string.IsNullOrWhiteSpace(generatorVersion) ||
            attribute.ConstructorArguments[4].Value is not GeneratedAbiIdentity ||
            attribute.ConstructorArguments[5].Value is not GeneratedSchemaVersion ||
            !SymbolEqualityComparer.Default.Equals(manifestType.ContainingAssembly, owner))
            return null;

        return manifestType;
    }

    private static ReferencedManifestAnalysis AnalyzeReferencedManifestBootstraps(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        // Key by assembly + manifest identity so multiple alias references do not
        // emit duplicate registrations. Prefer global reachability when present,
        // otherwise the lexicographically first valid alias.
        var legacy = new SortedSet<string>(StringComparer.Ordinal);
        var manifests = new Dictionary<(string Assembly, string Manifest), ReferencedManifestBootstrapModel>();
        foreach (var reference in compilation.References)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly)
                continue;

            foreach (var attribute in assembly.GetAttributes())
            {
                var attributeName = attribute.AttributeClass?.ToDisplayString();
                // When a 4.x reference is rebound to 5.x Abstractions, Roslyn resolves
                // the attribute type but not its removed five-argument constructor.
                // ConstructorArguments is empty in that case, including the API number.
                if (attributeName == LegacyAssemblyManifestAttributeMetadataName ||
                    attributeName == GeneratedAssemblyManifestAttributeMetadataName &&
                    (attribute.AttributeConstructor is null ||
                     attribute.ConstructorArguments.Length >= 2 && attribute.ConstructorArguments[1].Value is 6))
                {
                    legacy.Add(assembly.Identity.ToString());
                    continue;
                }
                if (GetCurrentManifestType(attribute, assembly) is not { } manifestType)
                    continue;

                var hasRegisterMethod = manifestType.GetMembers("Register")
                    .OfType<IMethodSymbol>()
                    .Any(static method =>
                        method.IsStatic &&
                        method.DeclaredAccessibility == Accessibility.Public &&
                        method.MethodKind == MethodKind.Ordinary &&
                        method.Arity == 0 &&
                        method.Parameters.Length == 0 &&
                        method.ReturnsVoid);
                var hasInstance = manifestType.GetMembers("Instance")
                    .Any(static member =>
                        member is IFieldSymbol &&
                        member.IsStatic &&
                        member.DeclaredAccessibility == Accessibility.Public);
                if (!hasRegisterMethod && !hasInstance)
                    continue;

                var identity = assembly.Identity.ToString();
                var manifestName = manifestType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                var aliases = reference.Properties.Aliases;
                var selectedAlias = aliases.IsDefaultOrEmpty ||
                                    aliases.Any(static alias => alias == "global")
                    ? null
                    : aliases.OrderBy(static alias => alias, StringComparer.Ordinal).First();
                var key = (identity, manifestName);
                var candidate = new ReferencedManifestBootstrapModel(
                    identity, manifestName, hasRegisterMethod, selectedAlias);
                if (!manifests.TryGetValue(key, out var current) ||
                    (current.ExternAlias is not null &&
                     (selectedAlias is null ||
                      string.CompareOrdinal(selectedAlias, current.ExternAlias) < 0)))
                {
                    manifests[key] = candidate;
                }
            }
        }

        return new ReferencedManifestAnalysis(manifests.Values
            .OrderBy(static manifest => manifest.AssemblyIdentity, StringComparer.Ordinal)
            .ThenBy(static manifest => manifest.ManifestTypeName, StringComparer.Ordinal)
            .ToImmutableArray(), legacy.ToImmutableArray());
    }

    private static string GenerateReferencedManifestBootstrap(
        EquatableArray<ReferencedManifestBootstrapModel> manifests)
    {
        if (manifests.Length == 0)
            return string.Empty;

        var sb = new StringBuilder();
        var writer = new CodeWriter(sb);
        writer.WriteLine("// <auto-generated/>");
        writer.WriteLine("#nullable enable");
        foreach (var alias in manifests
                     .Select(static manifest => manifest.ExternAlias)
                     .Where(static alias => alias is not null)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(static alias => alias, StringComparer.Ordinal))
        {
            writer.WriteLine($"extern alias {EscapeIdentifier(alias!)};");
        }
        writer.WriteLine();
        writer.WriteLine("namespace SharpLink.Generated;");
        writer.WriteLine();
        writer.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        writer.OpenBlock("internal static class __SharpLinkGeneratedReferencedAssemblyBootstrap");
        writer.WriteLine("[global::System.Runtime.CompilerServices.ModuleInitializer]");
        writer.OpenBlock("internal static void RegisterReferencedAssemblies()");
        foreach (var manifest in manifests)
        {
            var typeReference = manifest.ExternAlias is null
                ? manifest.ManifestTypeName
                : EscapeIdentifier(manifest.ExternAlias) + "::" +
                  manifest.ManifestTypeName.Substring("global::".Length);
            if (manifest.HasRegisterMethod)
                writer.WriteLine($"{typeReference}.Register();");
            else
                writer.WriteLine($"global::SharpLink.Abstractions.Generated.SharpLinkGeneratedAssemblyCatalog.Register({typeReference}.Instance);");
        }
        writer.CloseBlock();
        writer.CloseBlock();
        return sb.ToString();
    }
}
