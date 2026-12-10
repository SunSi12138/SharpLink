namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private static ImmutableArray<InvalidRpcMethodModel> GetInvalidRpcMethodDiagnostics(
        GeneratorAttributeSyntaxContext context,
        CancellationToken _)
    {
        if (context.TargetSymbol is not INamedTypeSymbol symbol || symbol.TypeKind != TypeKind.Interface)
            return ImmutableArray<InvalidRpcMethodModel>.Empty;
        if (!InheritsIService(symbol))
            return ImmutableArray<InvalidRpcMethodModel>.Empty;

        var list = ImmutableArray.CreateBuilder<InvalidRpcMethodModel>();
        foreach (var method in GetConflictingInheritedRpcSignatures(symbol))
        {
            list.Add(new InvalidRpcMethodModel(
                InvalidRpcMethodKind.InheritedSignatureConflict,
                method.Name,
                "inherited declarations with the same CLR signature must agree on semantics and resolve to a single C# member; if multiple parents declare it independently, redeclare the method explicitly on the derived contract",
                method.Locations.FirstOrDefault() ?? symbol.Locations.FirstOrDefault()));
        }
        foreach (var method in GetContractMethods(symbol))
        {
            var isOneWay = false;
            if (method.IsStatic)
            {
                list.Add(new InvalidRpcMethodModel(
                    InvalidRpcMethodKind.Static,
                    method.Name,
                    "RPC routes must be instance methods",
                    method.Locations.FirstOrDefault()));
            }
            if (!HasValidCallContextParameter(method) || HasContextOverloadCollision(symbol, method))
            {
                list.Add(new InvalidRpcMethodModel(InvalidRpcMethodKind.ContractMember, method.Name,
                    "a server-injected call context must be the last parameter, use its default value, and not distinguish overloads on the wire",
                    method.Locations.FirstOrDefault()));
            }
            if (GetTypedContextError(method) is { } typedContextError)
                list.Add(new InvalidRpcMethodModel(InvalidRpcMethodKind.ContractMember, method.Name,
                    typedContextError, method.Locations.FirstOrDefault()));
            if (HasByReferenceSignature(method))
            {
                list.Add(new InvalidRpcMethodModel(
                    InvalidRpcMethodKind.ByReference,
                    method.Name,
                    "ref, ref readonly, in, and out values have no supported RPC wire model",
                    method.Locations.FirstOrDefault()));
            }
            if (!IsSupportedRpcReturnType(method.ReturnType))
            {
                list.Add(new InvalidRpcMethodModel(
                    InvalidRpcMethodKind.ReturnType,
                    method.Name,
                    method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    method.Locations.FirstOrDefault()));
            }
            foreach (var attribute in method.GetAttributes())
            {
                if (IsOnewayAttribute(attribute))
                    isOneWay = true;
                if (!IsTimeoutAttribute(attribute))
                    continue;
                if (TryGetTimeoutSeconds(attribute, out var seconds) &&
                    !TryValidateTimeoutSeconds(seconds, out var detail))
                {
                    list.Add(new InvalidRpcMethodModel(
                        InvalidRpcMethodKind.Timeout,
                        method.Name,
                        detail,
                        attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? method.Locations.FirstOrDefault()));
                }
            }
            if (isOneWay && !IsValidOnewayReturnType(method.ReturnType))
            {
                list.Add(new InvalidRpcMethodModel(
                    InvalidRpcMethodKind.OnewayReturn,
                    method.Name,
                    "only non-generic Task or ValueTask returns are supported",
                    method.Locations.FirstOrDefault()));
            }
        }

        return list.ToImmutable();
    }

    private static ImmutableArray<InvalidCancellationTokenMethodModel> GetInvalidCancellationTokenMethods(
        GeneratorAttributeSyntaxContext context,
        CancellationToken _)
    {
        if (context.TargetSymbol is not INamedTypeSymbol symbol || symbol.TypeKind != TypeKind.Interface)
            return ImmutableArray<InvalidCancellationTokenMethodModel>.Empty;
        if (!InheritsIService(symbol))
            return ImmutableArray<InvalidCancellationTokenMethodModel>.Empty;

        var list = ImmutableArray.CreateBuilder<InvalidCancellationTokenMethodModel>();
        foreach (var method in GetContractMethods(symbol))
        {
            var cancellationTokenCount = method.Parameters.Count(IsCancellationTokenParameter);
            if (cancellationTokenCount <= 1)
                continue;

            list.Add(new InvalidCancellationTokenMethodModel(
                method.Name,
                method.Locations.FirstOrDefault()));
        }

        return list.ToImmutable();
    }

    private static ImmutableArray<InvalidControlParameterOrderModel> GetInvalidControlParameterOrderMethods(
        GeneratorAttributeSyntaxContext context,
        CancellationToken _)
    {
        if (context.TargetSymbol is not INamedTypeSymbol symbol || symbol.TypeKind != TypeKind.Interface ||
            !InheritsIService(symbol))
            return ImmutableArray<InvalidControlParameterOrderModel>.Empty;

        var list = ImmutableArray.CreateBuilder<InvalidControlParameterOrderModel>();
        foreach (var method in GetContractMethods(symbol))
        {
            if (HasValidControlParameterOrder(method))
                continue;
            list.Add(new InvalidControlParameterOrderModel(method.Name, method.Locations.FirstOrDefault()));
        }
        return list.ToImmutable();
    }

    private static bool HasContextOverloadCollision(INamedTypeSymbol contract, IMethodSymbol method)
        => method.Parameters.Any(IsCallContextParameter) && GetContractMethods(contract).Any(other =>
            other.Name == method.Name && !SymbolEqualityComparer.Default.Equals(other, method) &&
            other.Parameters.Where(p => !IsControlParameter(p)).Select(p => GetTypeName(p.Type))
                .SequenceEqual(method.Parameters.Where(p => !IsControlParameter(p)).Select(p => GetTypeName(p.Type))));

    private static bool HasInvalidRpcMethodShape(INamedTypeSymbol interfaceSymbol)
    {
        if (GetConflictingInheritedRpcSignatures(interfaceSymbol).Any())
            return true;

        return GetContractMethods(interfaceSymbol)
            .Any(m =>
                !IsSupportedRpcReturnType(m.ReturnType) ||
                m.IsStatic ||
                HasByReferenceSignature(m) ||
                ContainsRefLikeType(m.ReturnType) ||
                m.Parameters.Any(static parameter => ContainsRefLikeType(parameter.Type)) ||
                ContainsPointerOrFunctionPointer(m.ReturnType) ||
                m.Parameters.Any(static parameter => ContainsPointerOrFunctionPointer(parameter.Type)) ||
                m.Parameters.Count(IsCancellationTokenParameter) > 1 ||
                !HasValidControlParameterOrder(m) || !HasValidCallContextParameter(m) ||
                HasContextOverloadCollision(interfaceSymbol, m) ||
                HasInvalidMethodAttributes(m) || GetTypedContextError(m) is not null);
    }

    private static int? GetTypedInterceptionMode(IMethodSymbol method)
    {
        var typed = method.GetAttributes().FirstOrDefault(static a => a.AttributeClass?.ToDisplayString() ==
            "SharpLink.Abstractions.RpcTypedInterceptionAttribute");
        return typed is null ? null :
            typed.ConstructorArguments.Length != 0 && typed.ConstructorArguments[0].Value is byte mode ? mode : 0;
    }

    private static string? GetTypedContextError(IMethodSymbol method)
        => GetTypedInterceptionMode(method) switch
        {
            null or 0 => null,
            1 when method.Parameters.Any(static p => IsCallContextParameter(p) &&
                GetTypeName(p.Type) == "global::SharpLink.Abstractions.SharpLinkCallContextSnapshot")
                => "typed explicit context cannot supply a reference snapshot; use SharpLinkCallContextValue or select Ambient",
            1 => null,
            _ => "typed interception requires the Ambient or Explicit context mode"
        };

    private static bool IsValidOnewayReturnType(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { Arity: 0 } named ||
            named.ContainingNamespace.ToDisplayString() != "System.Threading.Tasks")
        {
            return false;
        }
        return named.Name is "Task" or "ValueTask";
    }

    private static bool HasByReferenceSignature(IMethodSymbol method)
        => method.ReturnsByRef || method.ReturnsByRefReadonly ||
           method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None);

    private static bool HasInvalidMethodAttributes(IMethodSymbol method)
    {
        var isOneWay = false;
        foreach (var attribute in method.GetAttributes())
        {
            if (IsOnewayAttribute(attribute))
                isOneWay = true;
            else if (IsTimeoutAttribute(attribute) &&
                TryGetTimeoutSeconds(attribute, out var seconds) &&
                !TryValidateTimeoutSeconds(seconds, out _))
            {
                return true;
            }
        }
        return isOneWay && !IsValidOnewayReturnType(method.ReturnType);
    }

    private static bool ContainsPointerOrFunctionPointer(ITypeSymbol type)
        => type switch
        {
            IPointerTypeSymbol => true,
            IFunctionPointerTypeSymbol => true,
            IArrayTypeSymbol arrayType => ContainsPointerOrFunctionPointer(arrayType.ElementType),
            INamedTypeSymbol namedType => namedType.TypeArguments.Any(ContainsPointerOrFunctionPointer),
            _ => false
        };
}
