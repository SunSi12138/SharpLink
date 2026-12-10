namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private static string GetTypedRequestType(RpcInterfaceModel model, RpcMethodModel method)
        => GetPayloadParameters(method).Length == 0
            ? "global::SharpLink.Abstractions.RpcEmptyRequest"
            : GetHelperTypeReference(model, GetRequestType(model, method));

    private static string GetTypedResultType(RpcMethodModel method)
        => method.IsStreamReturn ? $"global::System.Collections.Generic.IAsyncEnumerable<{method.DisplayStreamItemType}>"
            : method.IsVoid ? "global::SharpLink.Abstractions.SharpLinkTypedNoResult"
            : GetResponseType(method);

    private static string GetTypedContextPolicyExpression(RpcMethodModel method)
        => method.TypedContextMode == 1 ? "SharpLinkTypedContextMode.Explicit" : "SharpLinkTypedContextMode.Ambient";

    private static string GetTypedMethodContainer(RpcInterfaceModel model) => model.Name + "SharpLinkMethods";

    private static string GetTypedMethodName(RpcInterfaceModel model, RpcMethodModel method)
        => EscapeIdentifier(HasOverloads(model, method) || method.Name == GetTypedMethodContainer(model)
            ? method.Name + "_" + GetMethodSuffix(method) : method.Name);

    private static string GetTypedRequestName(RpcInterfaceModel model, RpcMethodModel method)
        => HasOverloads(model, method) ? $"{model.Name}_{method.Name}Request_{GetMethodSuffix(method)}" :
            $"{model.Name}_{method.Name}Request";

    private static bool HasOverloads(RpcInterfaceModel model, RpcMethodModel method)
        => model.Methods.Count(candidate => candidate.Name == method.Name) > 1;

    private static void AppendTypedMethodBindings(StringBuilder sb, RpcInterfaceModel model)
    {
        sb.AppendLine("/// <summary>Typed interceptor bindings for generated methods of this contract.</summary>");
        sb.AppendLine($"public static class {GetTypedMethodContainer(model)}");
        sb.AppendLine("{");
        foreach (var method in model.Methods.Where(static method => method.TypedContextMode.HasValue))
        {
            var context = GetTypedContextPolicyExpression(method);
            sb.AppendLine("    /// <summary>Gets the closed binding for this RPC method.</summary>");
            sb.AppendLine($"    public static SharpLinkTypedMethod<{GetTypedRequestType(model, method)}, {GetTypedResultType(method)}> {GetTypedMethodName(model, method)} {{ get; }} =");
            sb.AppendLine($"        new({GetMethodDescriptorExpression(model, method)}, {context}, typeof({model.FullName}));");
        }
        sb.AppendLine("}");
    }

    private static void AppendTypedStubMembers(StringBuilder sb, RpcInterfaceModel model)
    {
        foreach (var method in model.Methods.Where(static method => method.TypedContextMode.HasValue))
        {
            var request = GetTypedRequestType(model, method);
            var result = GetTypedResultType(method);
            var suffix = GetMethodSuffix(method);
            var streams = GetStreamParameters(method);
            var constructor = streams.Length == 0 ? "" : "(" + string.Join(", ",
                streams.Select(static p => $"IAsyncEnumerable<{p.DisplayStreamItemType}> stream_{p.Name}")) + ")";
            sb.AppendLine($"    private readonly struct __TypedTerminal_{suffix}{constructor} : IRpcGeneratedTypedTerminal<{request}, {result}>");
            sb.AppendLine("    {");
            sb.AppendLine($"        public ValueTask<{result}> Invoke(object service, {request} request, SharpLinkCallContextValue context, CancellationToken token)");
            sb.AppendLine("        {");
            foreach (var p in GetPayloadParameters(method).Where(static p => !p.IsValueType && !p.PayloadNullable))
            {
                sb.AppendLine($"            if (request.{EscapeIdentifier(p.Name)} is null)");
                sb.AppendLine($"                throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, \"Replacement argument {p.Name} is null.\");");
            }
            var arguments = string.Join(", ", method.Parameters.Select(static p =>
                p.IsStream ? $"stream_{p.Name}" : p.IsCancellationToken ? "token" :
                p.IsCallContextValue ? "context" :
                p.IsCallContext ? "SharpLinkCallContext.Current!" : $"request.{EscapeIdentifier(p.Name)}"));
            var call = $"(({model.FullName})service).{EscapeIdentifier(method.Name)}({arguments})";
            if (method.IsStreamReturn)
                sb.AppendLine($"            return ValueTask.FromResult<{result}>({call});");
            else if (method.IsVoid)
                sb.AppendLine($"            return RpcGeneratedTypedCompletion.CompleteAsync({(method.ReturnsValueTask ? call : $"new ValueTask({call})")});");
            else if (method.ReturnsValueTask)
                sb.AppendLine($"            return {call};");
            else
                sb.AppendLine($"            return new ValueTask<{result}>({call});");
            sb.AppendLine("        }");
            sb.AppendLine("    }");

            if (method.IsStreamReturn)
            {
                sb.AppendLine($"    private async ValueTask __AwaitTypedStream_{suffix}(ValueTask<{result}> pending, IRpcGeneratedServerBridge bridge, long requestId, RpcMethodDescriptor method, CancellationToken cancellationToken)");
                sb.AppendLine("    {");
                sb.AppendLine("        var stream = await pending.ConfigureAwait(false);");
                sb.AppendLine("        __ValidateResponse(stream, false);");
                sb.AppendLine($"        await RpcGeneratedTypedCompletion.PumpStreamAsync(bridge, requestId, stream, {GetStubResponseCodecField(method)}, method, cancellationToken, {GetTypedContextPolicyExpression(method)}).ConfigureAwait(false);");
                sb.AppendLine("    }");
            }
            else if (StubWritesResponse(method) && !method.ReturnsValueTask)
            {
                AppendStubResponseAwaitHelper(sb, method, pooled: false, typedValueTask: true);
            }
        }
    }

    private static void AppendTypedStubEntry(StringBuilder sb, RpcInterfaceModel model, RpcMethodModel method,
        IReadOnlyDictionary<string, string> concreteCodecTypes)
    {
        var payload = GetPayloadParameters(method);
        var request = payload.Length == 0 ? "default(global::SharpLink.Abstractions.RpcEmptyRequest)" :
            $"new {GetTypedRequestType(model, method)}({string.Join(", ", payload.Select(static p => "arg_" + p.Name))})";
        var suffix = GetMethodSuffix(method);
        var binding = $"{GetHelperTypeReference(model, GetTypedMethodContainer(model))}.{GetTypedMethodName(model, method)}";
        var terminal = $"new __TypedTerminal_{suffix}({string.Join(", ", GetStreamParameters(method).Select(static p => "stream_" + p.Name))})";
        sb.AppendLine("                if (bridge is IRpcGeneratedTypedServerBridge typedBridge &&");
        sb.AppendLine($"                    typedBridge.TryInvokeTyped({binding}, requestId, service, {request}, cancellationToken, in entryDeadline, {terminal}, out var typedResult))");
        sb.AppendLine("                {");
        if (method.IsVoid)
        {
            sb.AppendLine("                    return RpcGeneratedTypedCompletion.DrainAsync(typedResult);");
        }
        else
        {
            sb.AppendLine("                    if (typedResult.IsCompletedSuccessfully)");
            sb.AppendLine("                    {");
            if (method.IsStreamReturn)
            {
                sb.AppendLine("                        var stream = typedResult.GetAwaiter().GetResult();");
                sb.AppendLine("                        __ValidateResponse(stream, false);");
                sb.AppendLine($"                        return RpcGeneratedTypedCompletion.PumpStreamAsync(bridge, requestId, stream, {GetStubResponseCodecField(method)}, method, cancellationToken, {GetTypedContextPolicyExpression(method)});");
            }
            else
            {
                AppendStubCompletedResponse(sb, method, "typedResult.GetAwaiter().GetResult()", "                        ");
                sb.AppendLine("                        return ValueTask.CompletedTask;");
            }
            sb.AppendLine("                    }");
            if (method.IsStreamReturn)
                sb.AppendLine($"                    return __AwaitTypedStream_{suffix}(typedResult, bridge, requestId, method, cancellationToken);");
            else
            {
                if (CanPoolUnaryStubResult(method, concreteCodecTypes))
                {
                    var pool = $"__UnaryResultPool<{GetResponseType(method)}>";
                    sb.AppendLine($"                    if ({pool}.Enabled)");
                    sb.AppendLine($"                        return {pool}.WriteAsync(typedResult, {GetStubResponseCodecField(method)}, output!, method.ResponseNullable);");
                }
                else if (CanPoolClientStreamStubResult(method, concreteCodecTypes))
                {
                    sb.AppendLine($"                    if (__ClientStreamResultLifetime<{GetResponseType(method)}>.Poolable)");
                    sb.AppendLine($"                        return __AwaitPooledClientStreamResultAsync_{suffix}(typedResult, output!, method.ResponseNullable);");
                }
                sb.AppendLine($"                    return __AwaitValueTaskResultAsync_{suffix}(typedResult, output!, method.ResponseNullable);");
            }
        }
        sb.AppendLine("                }");
    }
}
