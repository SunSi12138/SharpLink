namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private sealed class SharpPackSidecarAnalysis
    {
        private readonly Compilation _compilation;
        private readonly INamedTypeSymbol? _sharpPackable;
        private readonly INamedTypeSymbol? _formatterFactory;
        private readonly INamedTypeSymbol? _contextFormatterFactory;
        private readonly Dictionary<string, int> _states = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SharpPackSidecarModel> _sidecars = new(StringComparer.Ordinal);
        private readonly List<SharpPackCollectionModel> _collections = [];
        private readonly HashSet<ITypeSymbol> _imported = new(SymbolEqualityComparer.Default);
        private readonly List<SharpPackIntegrationDiagnosticModel> _diagnostics = [];
        private readonly HashSet<string> _diagnosticKeys = new(StringComparer.Ordinal);

        internal SharpPackSidecarAnalysis(Compilation compilation)
        {
            _compilation = compilation;
            _sharpPackable = compilation.GetTypeByMetadataName("SharpPack.ISharpPackable`1");
            _formatterFactory = compilation.GetTypeByMetadataName("SharpPack.ISharpPackFormatterFactory`1");
            _contextFormatterFactory = compilation.GetTypeByMetadataName(
                "SharpPack.ISharpPackContextFormatterFactory`1");
        }

        internal void AnalyzeRoot(ITypeSymbol rootType)
            => _ = AnalyzeType(rootType, GetTypeName(rootType), rootType.Locations.FirstOrDefault());

        internal void Report(string typeName, string detail, Location? location)
        {
            var key = typeName + "|" + detail;
            if (!_diagnosticKeys.Add(key))
                return;
            _diagnostics.Add(new SharpPackIntegrationDiagnosticModel(typeName, detail, location));
        }

        internal SharpPackIntegrationAnalysisResult ToResult()
            => new(
                _sidecars.Values
                    .OrderBy(static item => item.TypeName, StringComparer.Ordinal)
                    .ToImmutableArray(),
                _collections.ToImmutableArray(),
                _diagnostics.ToImmutableArray(),
                HasBindings: true);

        private bool AnalyzeType(ITypeSymbol type, string path, Location? location, INamedTypeSymbol? owner = null)
        {
            var typeName = GetTypeName(type);
            if (_states.TryGetValue(typeName, out var existingState))
                return existingState != 3;

            if (type is ITypeParameterSymbol || ContainsTypeParameter(type))
                return Fail(typeName, path, "the payload path contains an unresolved generic type parameter", location);
            if (type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer || type.IsRefLikeType)
                return Fail(typeName, path, "pointer, function-pointer, and ref-like shapes are not supported", location);

            RecordCollection(type, owner);

            if (type is IArrayTypeSymbol array)
            {
                if (array.Rank is < 1 or > 4)
                    return Fail(typeName, path, $"SharpPack does not provide an array formatter for rank {array.Rank}", location);
                _states[typeName] = 1;
                var ok = AnalyzeType(array.ElementType, path + " -> element", location, owner);
                _states[typeName] = ok ? 2 : 3;
                return ok;
            }

            if (type is not INamedTypeSymbol named)
                return Fail(typeName, path, "the CLR type shape is not a closed named type", location);

            if (named.TypeKind == TypeKind.Enum || named.IsUnmanagedType)
            {
                _states[typeName] = 2;
                return true;
            }

            if (IsCurrentCompilationSharpPackGeneratedSupport(_compilation, named))
            {
                _states[typeName] = 1;
                var ok = true;
                foreach (var dependency in
                         GetSharpPackGeneratedDependencies(
                             _compilation,
                             named))
                {
                    ValidateSharpPackSidecarMetadata(
                        _compilation,
                        this,
                        dependency.Type);
                    ok &= AnalyzeType(
                        dependency.Type,
                        path + " -> " + dependency.PathSegment,
                        dependency.Location ?? location,
                        _compilation.IsSymbolAccessibleWithin(named, _compilation.Assembly) ? named : owner);
                }

                _states[typeName] = ok ? 2 : 3;
                return ok;
            }

            if (HasExistingSharpPackSupport(named))
            {
                CollectImportedCollections(named, 0);
                _states[typeName] = 2;
                return true;
            }

            if (IsSharpPackWellKnownManagedType(named))
            {
                _states[typeName] = 2;
                return true;
            }

            if (IsSharpPackKnownGenericType(named))
            {
                _states[typeName] = 1;
                var ok = true;
                for (var index = 0; index < named.TypeArguments.Length; index++)
                {
                    ok &= AnalyzeType(
                        named.TypeArguments[index],
                        path + $" -> type argument {index + 1}",
                        location, owner);
                }
                _states[typeName] = ok ? 2 : 3;
                return ok;
            }

            if (named.SpecialType == SpecialType.System_Object ||
                named.TypeKind is TypeKind.Interface or TypeKind.Delegate ||
                named.IsAbstract)
            {
                return Fail(
                    typeName,
                    path,
                    "the type is abstract/non-instantiable or requires runtime-polymorphic formatter selection",
                    location);
            }

            if (named.TypeKind is not (TypeKind.Class or TypeKind.Struct))
                return Fail(typeName, path, $"type kind '{named.TypeKind}' is not supported by sidecar generation", location);

            if (!_compilation.IsSymbolAccessibleWithin(named, _compilation.Assembly))
                return Fail(typeName, path, "the type itself is not accessible to generated Contract code", location);

            _states[typeName] = 1;
            if (!TryBuildSidecar(named, out var sidecar, out var failure, out var failureLocation))
            {
                _states[typeName] = 3;
                return Fail(typeName, path, failure, failureLocation ?? location);
            }

            var success = true;
            foreach (var member in sidecar.Members)
            {
                var symbol = FindMember(named, member.Name);
                var memberType = symbol is null ? null : GetMemberType(symbol);
                if (memberType is null)
                {
                    success = false;
                    Fail(
                        typeName,
                        path + " -> member '" + member.Name + "'",
                        "member type metadata cannot be resolved",
                        failureLocation ?? location);
                    continue;
                }
                success &= AnalyzeType(
                    memberType,
                    path + " -> member '" + member.Name + "'",
                    symbol!.Locations.FirstOrDefault() ?? location);
            }

            if (!success)
            {
                _states[typeName] = 3;
                return false;
            }

            _sidecars[typeName] = sidecar;
            _states[typeName] = 2;
            return true;
        }

        private void RecordCollection(ITypeSymbol type, INamedTypeSymbol? owner = null)
        {
            // Use the same closed collection shapes as SchemaBuilder. Byte sequences
            // are scalar Bytes, and Nullable is a presence marker, not an entry.
            if (!DtoAnalysisState.TryGetCollection(type, out var kind, out var element, out _, out _) ||
                kind == GeneratedCodecKind.Nullable || element?.SpecialType == SpecialType.System_Byte)
                return;

            SharpPackCollectionBridge? bridge = null;
            if (!_compilation.IsSymbolAccessibleWithin(type, _compilation.Assembly))
            {
                if (owner is null || !_compilation.IsSymbolAccessibleWithin(type, owner))
                    return;
                bridge = GetCollectionBridge(owner);
                if (bridge is null)
                    return;
            }
            _collections.Add(new SharpPackCollectionModel(GetTypeName(type), kind, bridge));
        }

        // SharpPackInclude permits a private member such as an array of a nested
        // private enum. Only its partial owner can name that closed collection.
        private static SharpPackCollectionBridge? GetCollectionBridge(INamedTypeSymbol owner)
        {
            var scopes = new Stack<string>();
            for (var current = owner; current is not null; current = current.ContainingType)
            {
                if (current.IsFileLocal ||
                    current.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not TypeDeclarationSyntax declaration ||
                    !declaration.Modifiers.Any(static modifier => modifier.ValueText == "partial"))
                    return null;

                var kind = declaration is RecordDeclarationSyntax record
                    ? "record " + record.ClassOrStructKeyword.ValueText
                    : declaration.Keyword.ValueText;
                var parameters = declaration.TypeParameterList is { } list
                    ? "<" + string.Join(", ", list.Parameters.Select(static p =>
                        (p.VarianceKeyword.ValueText.Length == 0 ? "" : p.VarianceKeyword.ValueText + " ") + p.Identifier.Text)) + ">"
                    : "";
                scopes.Push($"partial {kind} {declaration.Identifier.Text}{parameters} {{");
            }
            if (!owner.ContainingNamespace.IsGlobalNamespace)
                scopes.Push($"namespace {owner.ContainingNamespace.ToDisplayString()} {{");
            return new SharpPackCollectionBridge(GetTypeName(owner), string.Join("\n", scopes), new string('}', scopes.Count));
        }

        // A referenced SharpPack-generated object supplies its own formatter, but
        // its nested collections still resolve against the calling manifest's context.
        // Keep this walk separate from sidecar selection and wire identity analysis.
        private void CollectImportedCollections(ITypeSymbol type, int depth)
        {
            if (depth > DtoAnalysisState.MaximumDepth || type.IsUnmanagedType ||
                type.TypeKind == TypeKind.Error || ContainsTypeParameter(type) || !_imported.Add(type))
                return;

            RecordCollection(type);
            if (type is IArrayTypeSymbol array)
            {
                CollectImportedCollections(array.ElementType, depth + 1);
                return;
            }
            if (type is not INamedTypeSymbol named)
                return;
            if (IsSharpPackKnownGenericType(named))
            {
                foreach (var argument in named.TypeArguments)
                    CollectImportedCollections(argument, depth + 1);
                return;
            }

            // A hand-written factory has no inferred member contract.
            if (!HasAttribute(named, "SharpPack", "SharpPackUnionAttribute") &&
                (!TryGetSharpPackGenerateType(named, out var generation) ||
                 generation == SharpPackGenerateTypeNoGenerate))
                return;
            foreach (var dependency in GetSharpPackGeneratedDependencies(_compilation, named))
                CollectImportedCollections(dependency.Type, depth + 1);
        }

        private bool TryBuildSidecar(
            INamedTypeSymbol type,
            out SharpPackSidecarModel sidecar,
            out string failure,
            out Location? failureLocation)
        {
            var members = new List<(ISymbol Symbol, ITypeSymbol Type, int Order)>();
            var memberByName = new Dictionary<string, int>(StringComparer.Ordinal);
            var hierarchy = new Stack<INamedTypeSymbol>();
            for (var current = type;
                 current is not null && current.SpecialType != SpecialType.System_Object;
                 current = current.BaseType)
            {
                hierarchy.Push(current);
            }

            var sequentialOrder = 0;
            while (hierarchy.Count != 0)
            {
                var current = hierarchy.Pop();
                foreach (var symbol in current.GetMembers())
                {
                    if (symbol.IsStatic || symbol.IsImplicitlyDeclared || !symbol.CanBeReferencedByName ||
                        symbol is not (IFieldSymbol or IPropertySymbol))
                    {
                        continue;
                    }

                    var include = HasAttribute(symbol, "SharpPack", "SharpPackIncludeAttribute");
                    if (HasAttribute(symbol, "SharpPack", "SharpPackIgnoreAttribute"))
                        continue;

                    if (symbol is IPropertySymbol property &&
                        (property.IsIndexer || property.GetMethod is null))
                    {
                        continue;
                    }

                    var publicForRead = symbol.DeclaredAccessibility == Accessibility.Public &&
                        (symbol is not IPropertySymbol readableProperty ||
                         readableProperty.GetMethod?.DeclaredAccessibility == Accessibility.Public);
                    if (!publicForRead)
                    {
                        if (include)
                        {
                            sidecar = null!;
                            failure = $"member '{symbol.Name}' is explicitly included by SharpPack but is inaccessible to a sidecar formatter";
                            failureLocation = symbol.Locations.FirstOrDefault();
                            return false;
                        }
                        continue;
                    }

                    if (HasSharpPackCustomFormatterAttribute(symbol))
                    {
                        sidecar = null!;
                        failure = $"member '{symbol.Name}' uses a member-level SharpPack custom formatter that cannot be reproduced by the typed sidecar path";
                        failureLocation = symbol.Locations.FirstOrDefault();
                        return false;
                    }

                    var memberType = GetMemberType(symbol);
                    if (memberType is null)
                        continue;
                    var order = TryGetSharpPackOrder(symbol, out var explicitOrder)
                        ? explicitOrder
                        : sequentialOrder;
                    sequentialOrder++;

                    if (memberByName.TryGetValue(symbol.Name, out var existingIndex))
                    {
                        members[existingIndex] = (symbol, memberType, order);
                    }
                    else
                    {
                        memberByName.Add(symbol.Name, members.Count);
                        members.Add((symbol, memberType, order));
                    }
                }
            }

            if (members.Count >= 250)
            {
                sidecar = null!;
                failure = $"the SharpPack object envelope supports at most 249 members, but this shape exposes {members.Count}";
                failureLocation = type.Locations.FirstOrDefault();
                return false;
            }

            var duplicateOrder = members
                .GroupBy(static item => item.Order)
                .FirstOrDefault(static group => group.Count() > 1 && group.Any(item =>
                    TryGetSharpPackOrder(item.Symbol, out _)));
            if (duplicateOrder is not null)
            {
                sidecar = null!;
                failure = $"members use an ambiguous duplicate SharpPack order value {duplicateOrder.Key}";
                failureLocation = duplicateOrder.First().Symbol.Locations.FirstOrDefault();
                return false;
            }

            members = members
                .OrderBy(static item => item.Order)
                .ThenBy(static item => item.Symbol.Name, StringComparer.Ordinal)
                .ToList();

            if (!TrySelectConstruction(
                    type,
                    members,
                    out var constructorMembers,
                    out failure,
                    out failureLocation))
            {
                sidecar = null!;
                return false;
            }

            sidecar = new SharpPackSidecarModel(
                GetTypeName(type),
                "__SharpLinkSharpPackFormatter_" + Hashing.GetIdentifierHash(GetTypeName(type)),
                type.IsReferenceType,
                members.Select(static item => new SharpPackSidecarMemberModel(
                        item.Symbol.Name,
                        EscapeIdentifier(item.Symbol.Name),
                        GetTypeName(item.Type),
                        item.Type.ToDisplayString(FullyQualifiedNullableFormat),
                        item.Order))
                    .ToImmutableArray(),
                constructorMembers);
            failure = string.Empty;
            failureLocation = null;
            return true;
        }

        private bool TrySelectConstruction(
            INamedTypeSymbol type,
            List<(ISymbol Symbol, ITypeSymbol Type, int Order)> members,
            out ImmutableArray<string> constructorMembers,
            out string failure,
            out Location? failureLocation)
        {
            if (type.IsValueType)
            {
                var blocked = members.FirstOrDefault(static item => !CanInitialize(item.Symbol));
                if (blocked.Symbol is not null)
                {
                    constructorMembers = ImmutableArray<string>.Empty;
                    failure = $"value-type member '{blocked.Symbol.Name}' is not assignable during generated deserialization";
                    failureLocation = blocked.Symbol.Locations.FirstOrDefault();
                    return false;
                }

                constructorMembers = ImmutableArray<string>.Empty;
                failure = string.Empty;
                failureLocation = null;
                return true;
            }

            var constructors = type.InstanceConstructors
                .Where(ctor => !ctor.IsStatic &&
                    _compilation.IsSymbolAccessibleWithin(ctor, _compilation.Assembly))
                .ToImmutableArray();
            var parameterless = constructors.FirstOrDefault(static ctor => ctor.Parameters.Length == 0);
            if (parameterless is not null && members.All(static item => CanInitialize(item.Symbol)))
            {
                constructorMembers = ImmutableArray<string>.Empty;
                failure = string.Empty;
                failureLocation = null;
                return true;
            }

            var annotated = constructors
                .Where(static ctor => HasAttribute(ctor, "SharpPack", "SharpPackConstructorAttribute"))
                .ToImmutableArray();
            var candidates = annotated.IsDefaultOrEmpty ? constructors : annotated;
            var matches = new List<(IMethodSymbol Constructor, ImmutableArray<string> Members)>();
            var unsupportedByRefConstructor = false;
            foreach (var constructor in candidates)
            {
                // Sidecar deserialization reconstructs through ordinary value arguments.
                // A ref argument needs an addressable call site and an out argument
                // would overwrite the value just read from the wire. Preserve 'in',
                // whose implicit by-value call syntax is accepted by C#.
                if (constructor.Parameters.Any(static parameter =>
                        parameter.RefKind is RefKind.Ref or RefKind.Out or RefKind.RefReadOnlyParameter))
                {
                    unsupportedByRefConstructor = true;
                    continue;
                }
                var matchedNames = ImmutableArray.CreateBuilder<string>(constructor.Parameters.Length);
                var matchedSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                var valid = true;
                foreach (var parameter in constructor.Parameters)
                {
                    var member = members.FirstOrDefault(item =>
                        string.Equals(item.Symbol.Name, parameter.Name, StringComparison.OrdinalIgnoreCase) &&
                        SymbolEqualityComparer.Default.Equals(item.Type, parameter.Type));
                    if (member.Symbol is null)
                    {
                        valid = false;
                        break;
                    }
                    matchedNames.Add(member.Symbol.Name);
                    matchedSymbols.Add(member.Symbol);
                }
                if (!valid || members.Any(item =>
                        !matchedSymbols.Contains(item.Symbol) && !CanInitialize(item.Symbol)))
                {
                    continue;
                }
                matches.Add((constructor, matchedNames.ToImmutable()));
            }

            if (matches.Count == 1)
            {
                constructorMembers = matches[0].Members;
                failure = string.Empty;
                failureLocation = null;
                return true;
            }

            constructorMembers = ImmutableArray<string>.Empty;
            failure = matches.Count == 0
                ? unsupportedByRefConstructor
                    ? "ref/out constructor parameters cannot be reproduced by the generated by-value SharpPack sidecar; expose a value/in constructor or a supported member-assignment plan"
                    : "no accessible constructor/member-assignment plan can recreate the serialized public member set"
                : "multiple accessible constructors match the serialized public member set; select an authoritative SharpPack formatter or DTO wrapper";
            failureLocation = type.Locations.FirstOrDefault();
            return false;
        }

        private bool HasExistingSharpPackSupport(INamedTypeSymbol type)
        {
            foreach (var iface in type.AllInterfaces)
            {
                if ((_sharpPackable is not null &&
                     SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, _sharpPackable)) ||
                    (_formatterFactory is not null &&
                     SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, _formatterFactory)) ||
                    (_contextFormatterFactory is not null &&
                     SymbolEqualityComparer.Default.Equals(iface.OriginalDefinition, _contextFormatterFactory)))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsSharpPackWellKnownManagedType(INamedTypeSymbol type)
            => SharpPackWellKnownManagedTypes.Contains(GetMetadataName(type));

        private static bool IsSharpPackKnownGenericType(INamedTypeSymbol type)
            => type.IsGenericType &&
               SharpPackKnownGenericTypes.Contains(GetMetadataName(type.OriginalDefinition));

        private static string GetMetadataName(INamedTypeSymbol type)
        {
            var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            return string.IsNullOrEmpty(ns) ? type.MetadataName : ns + "." + type.MetadataName;
        }

        private static bool ContainsTypeParameter(ITypeSymbol type)
        {
            if (type is ITypeParameterSymbol)
                return true;
            if (type is IArrayTypeSymbol array)
                return ContainsTypeParameter(array.ElementType);
            return type is INamedTypeSymbol named &&
                   named.TypeArguments.Any(ContainsTypeParameter);
        }

        private static bool CanInitialize(ISymbol symbol)
            => symbol switch
            {
                IFieldSymbol field => !field.IsReadOnly &&
                    field.DeclaredAccessibility == Accessibility.Public,
                IPropertySymbol property =>
                    property.SetMethod?.DeclaredAccessibility == Accessibility.Public,
                _ => false
            };

        internal static ISymbol? FindMember(INamedTypeSymbol type, string memberName)
        {
            for (var current = type;
                 current is not null && current.SpecialType != SpecialType.System_Object;
                 current = current.BaseType)
            {
                var member = current.GetMembers(memberName)
                    .FirstOrDefault(static item => item is IFieldSymbol or IPropertySymbol);
                if (member is not null)
                    return member;
            }
            return null;
        }

        private static bool TryGetSharpPackOrder(ISymbol symbol, out int order)
        {
            foreach (var attribute in symbol.GetAttributes())
            {
                if (!IsAttribute(attribute, "SharpPack", "SharpPackOrderAttribute") ||
                    attribute.ConstructorArguments.Length == 0 ||
                    attribute.ConstructorArguments[0].Value is not int value)
                {
                    continue;
                }
                order = value;
                return true;
            }
            order = 0;
            return false;
        }

        private static bool HasSharpPackCustomFormatterAttribute(ISymbol symbol)
            => HasSharpPackMemberCustomFormatterAttribute(symbol);

        private bool Fail(string typeName, string path, string reason, Location? location)
        {
            _states[typeName] = 3;
            Report(
                typeName,
                $"{path}: {reason}. Use an explicit RpcCodec/RpcCodecAdapter, a supported DTO wrapper, or an authoritative SharpPack formatter.",
                location);
            return false;
        }
    }
}
