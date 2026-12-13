namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private const string UnaryRequestGeneratorMarker = "SharpLink.UnaryRequest";

    private static bool HasInvalidUnaryRequestProjection(INamedTypeSymbol contract, IMethodSymbol method)
    {
        _ = GetUnaryRequestProjection(contract, method, out var error);
        return error is not null;
    }

    private static IEnumerable<IMethodSymbol> GetConflictingWireOverloads(INamedTypeSymbol contract)
    {
        var used = new HashSet<long>();
        foreach (var method in GetContractMethods(contract))
        {
            var signature = method.Parameters.Where(static p => !IsControlParameter(p))
                .Select(static p => GetTypeName(p.Type)).ToArray();
            if (!used.Add(Hashing.GetMethodHash(method.Name, signature)) && !HasContextOverloadCollision(contract, method))
                yield return method;
        }
    }

    private static UnaryRequestProjectionModel? GetUnaryRequestProjection(
        INamedTypeSymbol contract, IMethodSymbol method, out string? error)
    {
        error = null;
        var attribute = method.GetAttributes().FirstOrDefault(static a => IsAttribute(a, "SharpLink.Sdk", "RpcRequestAttribute"));
        var payload = method.Parameters.Where(static p => !IsControlParameter(p) && !IsAsyncEnumerable(p.Type, out _)).ToArray();
        if (payload.Length < 2 || method.IsStatic || method.IsGenericMethod)
        {
            if (attribute is not null)
                error = "[RpcRequest] requires a generated call with at least two non-stream business parameters";
            return null;
        }

        if (attribute is not null)
        {
            if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is INamedTypeSymbol requestType)
                return GetExplicitUnaryRequest(requestType, payload, out error);
            error = "[RpcRequest] requires a request type";
            return null;
        }

        // An unmarked base does not own an RPC artifact; in that case the marked contract
        // introducing this route owns the wrapper. Marked parents retain their own wrapper.
        var declaring = method.ContainingType;
        var owner = HasRpcContractAttribute(declaring) ? declaring : contract;
        var shortName = owner.Name + "_" + method.Name + "_" +
                        string.Join("_", payload.Select(static p => ShortUnaryRequestType(p.Type)));
        // Reserve plain primitive spellings, and qualify every potentially ambiguous
        // custom type up front so adding an overload cannot rename an existing wrapper.
        string? suffix = null;
        string SignatureSuffix() => suffix ??= GetUnaryRequestSignatureSuffix(owner, method);
        var name = CanUseShortUnaryRequestName(owner, method, payload) ? shortName : shortName + "__" + SignatureSuffix();
        var namespaceParts = new Stack<string>();
        for (var current = owner.ContainingNamespace; !current.IsGlobalNamespace; current = current.ContainingNamespace)
            namespaceParts.Push(current.Name);
        var inSource = owner.Locations.Any(static location => location.IsInSource);
        if (inSource ? IsOccupied(name) : !HasGeneratedWrapper(name))
        {
            // Prefer an existing declaration over the readable name. Across a
            // ProjectReference the conflicting declaration might be internal and
            // invisible to the consumer, so always try the same qualified fallback.
            name = shortName + "__SharpLink_" + SignatureSuffix();
            if (inSource ? IsOccupied(name) : !HasGeneratedWrapper(name))
            {
                if (inSource)
                    error = $"'{string.Join(".", namespaceParts.Append(name))}' already exists; select a request with [RpcRequest]";
                // An external, previous-generation contract keeps its original projection.
                return null;
            }
        }
        var typeName = "global::" + string.Join(".", namespaceParts.Select(EscapeIdentifier).Append(name));

        bool IsOccupied(string candidate) => owner.ContainingNamespace.GetMembers(candidate)
            .Any(static member => member is INamespaceSymbol or INamedTypeSymbol { Arity: 0 });

        bool HasGeneratedWrapper(string candidate)
            => owner.ContainingAssembly.GetTypeByMetadataName(string.Join(".", namespaceParts.Append(candidate)))
                ?.GetAttributes().Any(static a =>
                    IsAttribute(a, "System.CodeDom.Compiler", "GeneratedCodeAttribute") &&
                    a.ConstructorArguments.Length == 2 && a.ConstructorArguments[0].Value is UnaryRequestGeneratorMarker) == true;

        var members = payload.Select(static p => char.ToUpperInvariant(p.Name[0]) + p.Name.Substring(1)).ToArray();
        if (members.Distinct(StringComparer.Ordinal).Count() != members.Length)
        {
            // CLR parameters are case-sensitive, and may even use the wrapper's type name.
            // Prefixing every original spelling preserves a one-to-one public member map.
            members = payload.Select(p => "_" + p.Name).ToArray();
        }
        // Keep unaffected names readable. A reserved name must also avoid any
        // existing normalized member (for example, getType and _GetType).
        for (var i = 0; i < members.Length; i++)
        {
            var member = members[i];
            if (!IsReservedRequestMember(member, name))
                continue;

            do { member = "_" + member; }
            while (IsReservedRequestMember(member, name) || Array.IndexOf(members, member) >= 0);
            members[i] = member;
        }
        return new UnaryRequestProjectionModel(typeName, name,
            inSource && SymbolEqualityComparer.Default.Equals(owner, contract),
            members.ToImmutableArray(), Enumerable.Range(0, payload.Length).ToImmutableArray());
    }

    private static bool IsReservedRequestMember(string member, string wrapper)
        => member == wrapper || member is nameof(object.Equals) or nameof(object.GetHashCode) or
            nameof(object.GetType) or nameof(object.ReferenceEquals) or nameof(object.ToString) or "Finalize" or "MemberwiseClone";

    private static bool CanUseShortUnaryRequestName(
        INamedTypeSymbol owner, IMethodSymbol method, IParameterSymbol[] payload)
        => owner.ContainingType is null && owner.Name.IndexOf('_') < 0 && method.Name.IndexOf('_') < 0 &&
           payload.All(static p => p.Type is INamedTypeSymbol { Arity: 0, SpecialType: not SpecialType.None }) &&
           !method.Parameters.Any(static p => IsAsyncEnumerable(p.Type, out _));

    private static string GetUnaryRequestSignatureSuffix(INamedTypeSymbol owner, IMethodSymbol method)
    {
        var signature = $"{StableUnaryRequestType(owner)}::{method.MetadataName}(" +
                        string.Join(",", method.Parameters.Select(static p => $"{p.RefKind}:{StableUnaryRequestType(p.Type)}")) +
                        $"):{StableUnaryRequestType(method.ReturnType)}";
        return Hashing.GetSha256(signature).Substring(0, 24);
    }

    private static string ShortUnaryRequestType(ITypeSymbol type)
        => type switch
        {
            IArrayTypeSymbol array => ShortUnaryRequestType(array.ElementType) + "Array" + array.Rank.ToString(InvariantCulture),
            INamedTypeSymbol named when named.Arity != 0 => named.Name + "Of" + string.Join("And", named.TypeArguments.Select(ShortUnaryRequestType)),
            INamedTypeSymbol named => named.Name,
            _ => type.Name
        };

    private static string StableUnaryRequestType(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
            return StableUnaryRequestType(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]";
        if (type is not INamedTypeSymbol named)
            return GetTypeName(type);
        var scope = named.ContainingType is { } containing
            ? StableUnaryRequestType(containing)
            : named.ContainingAssembly.Identity.Name + ":" + named.ContainingNamespace.ToDisplayString();
        return scope + "." + named.MetadataName + (named.Arity == 0 ? "" :
            "<" + string.Join(",", named.TypeArguments.Select(StableUnaryRequestType)) + ">");
    }

    private static UnaryRequestProjectionModel? GetExplicitUnaryRequest(
        INamedTypeSymbol type, IParameterSymbol[] payload, out string? error)
    {
        error = null;
        if (type.TypeKind != TypeKind.Struct || !type.IsReadOnly || type.IsRefLikeType || type.IsUnboundGenericType ||
            HasTypeParameter(type) || !IsPubliclyReachableContract(type))
        {
            error = "[RpcRequest] must name a publicly accessible, closed readonly struct";
            return null;
        }

        var members = type.GetMembers().Where(static member =>
                !member.IsStatic && member.DeclaredAccessibility == Accessibility.Public &&
                member is IFieldSymbol or IPropertySymbol)
            .ToArray();
        var names = ImmutableArray.CreateBuilder<string>(payload.Length);
        if (members.Length != payload.Length ||
            payload.Select(static p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != payload.Length)
        {
            error = "the request must expose exactly one public readable instance member per business parameter";
            return null;
        }
        foreach (var parameter in payload)
        {
            var matches = members.Where(member => SameRequestMember(member.Name, parameter.Name)).ToArray();
            var memberType = matches.Length == 1 ? matches[0] switch
            {
                IFieldSymbol field => field.Type,
                IPropertySymbol
                {
                    IsIndexer: false, ReturnsByRef: false, ReturnsByRefReadonly: false,
                    GetMethod.DeclaredAccessibility: Accessibility.Public
                } property => property.Type,
                _ => null
            } : null;
            if (!SymbolEqualityComparer.IncludeNullability.Equals(parameter.Type, memberType))
            {
                error = $"'{parameter.Name}' must match one readable member with exactly type '{parameter.Type}'";
                return null;
            }
            names.Add(matches[0].Name);
        }

        var required = members.Any(static member => member is IFieldSymbol { IsRequired: true } or IPropertySymbol { IsRequired: true });
        var constructorOrders = new List<int[]>();
        foreach (var constructor in type.InstanceConstructors)
        {
            if (constructor.DeclaredAccessibility != Accessibility.Public || constructor.Parameters.Length != payload.Length ||
                constructor.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
                (required && !constructor.GetAttributes().Any(static a =>
                    IsAttribute(a, "System.Diagnostics.CodeAnalysis", "SetsRequiredMembersAttribute"))))
                continue;
            var order = constructor.Parameters.Select(p => Array.FindIndex(payload, parameter =>
                SameRequestMember(parameter.Name, p.Name) && SymbolEqualityComparer.IncludeNullability.Equals(parameter.Type, p.Type))).ToArray();
            if (!order.Contains(-1) && order.Distinct().Count() == payload.Length)
                constructorOrders.Add(order);
        }
        if (constructorOrders.Count != 1)
        {
            error = "the request must have one public constructor whose named parameters exactly match the business parameters";
            return null;
        }

        return new UnaryRequestProjectionModel(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), null,
            EmitDeclaration: false, names.ToImmutable(), constructorOrders[0].ToImmutableArray());
    }

    private static bool SameRequestMember(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
