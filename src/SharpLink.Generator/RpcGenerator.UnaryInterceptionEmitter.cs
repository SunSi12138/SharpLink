namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private static string GetStubUnaryPayloadType(RpcParameterModel[] payload, string suffix) => payload.Length switch
    {
        0 => "global::SharpLink.Abstractions.RpcEmptyRequest",
        1 => payload[0].DisplayType,
        _ => $"__UnaryRequest_{suffix}"
    };

    private static string GetUnaryPayloadMember(int count, int index)
        => count == 1 ? "__payload" : $"__payload.Item{index + 1}";

    private static void AppendUnaryClientProjection(StringBuilder sb, string requestType, RpcParameterModel[] payload)
    {
        if (payload.Length > 1)
        {
            sb.AppendLine($$"""
                    public ValueTask<__Response> InterceptAsync<__Response, __Terminal>(RpcGeneratedUnaryInterceptors chain,
                        {{requestType}} request, SharpLinkUnaryCallContext context, __Terminal terminal)
                        where __Terminal : struct, IRpcGeneratedUnaryTerminal<{{requestType}}, __Response>
                        => chain.InvokeAsync<{{requestType}}, __Response, __Terminal>(request, context, terminal);
                """);
            return;
        }

        var type = payload[0].DisplayType;
        var value = $"request.{EscapeIdentifier(payload[0].Name)}";
        sb.AppendLine($$"""
                public ValueTask<__Response> InterceptAsync<__Response, __Terminal>(RpcGeneratedUnaryInterceptors chain,
                    {{requestType}} request, SharpLinkUnaryCallContext context, __Terminal terminal)
                    where __Terminal : struct, IRpcGeneratedUnaryTerminal<{{requestType}}, __Response>
                    => chain.InvokeAsync<{{type}}, __Response, __UnaryProjection<__Response, __Terminal>>(
                        {{value}}, context, new(terminal));

                private readonly struct __UnaryProjection<__Response, __Terminal>(__Terminal terminal)
                    : IRpcGeneratedUnaryTerminal<{{type}}, __Response>
                    where __Terminal : struct, IRpcGeneratedUnaryTerminal<{{requestType}}, __Response>
                {
                    public ValueTask<__Response> InvokeAsync({{type}} __payload)
                        => terminal.InvokeAsync(new {{requestType}}(__payload));
                }
            """);
    }

    private static void AppendStubUnaryInterception(StringBuilder sb, RpcMethodModel method,
        IReadOnlyDictionary<string, string> concreteCodecTypes)
    {
        var suffix = GetMethodSuffix(method);
        var payload = GetPayloadParameters(method);
        var type = GetStubUnaryPayloadType(payload, suffix);
        var value = payload.Length switch
        {
            0 => $"default({type})",
            1 => $"arg_{payload[0].Name}",
            _ => $"new {type}({string.Join(", ", payload.Select(p => $"arg_{p.Name}"))})"
        };
        var terminalArguments = string.Join(", ", method.Parameters.Where(static p => p.IsControl)
            .Select(static p => p.IsCancellationToken ? "cancellationToken" : $"arg_{p.Name}")
            .Prepend("entryDeadline").Prepend("requestId").Prepend("bridge").Prepend("impl"));
        sb.AppendLine("                if (bridge is global::SharpLink.Abstractions.IRpcGeneratedUnaryServerBridge { HasUnaryInterceptors: true } __unary)");
        sb.AppendLine("                {");
        sb.AppendLine($"                    var __typedPending = __unary.InvokeUnary<{type}, {GetResponseType(method)}, __UnaryTerminal_{suffix}>(in method, {value}, cancellationToken, in entryDeadline, new({terminalArguments}));");
        if (method.IsVoid)
        {
            sb.AppendLine("                    return RpcGeneratedUnaryInterceptors.WriteAcknowledgementAsync(__typedPending);");
        }
        else
        {
            sb.AppendLine("                    if (!__typedPending.IsCompletedSuccessfully)");
            sb.AppendLine("                    {");
            if (CanPoolUnaryStubResult(method, concreteCodecTypes))
            {
                var pool = $"__UnaryResultPool<{GetResponseType(method)}>";
                sb.AppendLine($"                        if ({pool}.Enabled)");
                sb.AppendLine($"                            return {pool}.WriteAsync(__typedPending, {GetStubResponseCodecField(method)}, output!, method.ResponseNullable);");
            }
            sb.AppendLine($"                        return __AwaitValueTaskResultAsync_{suffix}(__typedPending, output!, method.ResponseNullable);");
            sb.AppendLine("                    }");
            AppendStubCompletedResponse(sb, method, "__typedPending.GetAwaiter().GetResult()");
            sb.AppendLine("                    return ValueTask.CompletedTask;");
        }
        sb.AppendLine("                }");
    }

    private static void AppendStubUnaryTerminal(StringBuilder sb, RpcInterfaceModel model, RpcMethodModel method)
    {
        var suffix = GetMethodSuffix(method);
        var payload = GetPayloadParameters(method);
        var payloadType = GetStubUnaryPayloadType(payload, suffix);
        if (payload.Length > 1)
        {
            var parameters = string.Join(", ", payload.Select((p, i) => $"{p.DisplayType} item{i + 1}"));
            sb.AppendLine($"    private readonly struct {payloadType}({parameters})");
            sb.AppendLine("    {");
            for (var i = 0; i < payload.Length; i++)
                sb.AppendLine($"        internal readonly {payload[i].DisplayType} Item{i + 1} = item{i + 1};");
            sb.AppendLine("    }");
        }
        var response = GetResponseType(method);
        var controls = method.Parameters.Where(static p => p.IsControl)
            .Select(p => $"{p.DisplayType} __arg_{p.Name}").ToArray();
        var controlSignature = controls.Length == 0 ? "" : ", " + string.Join(", ", controls);
        var payloadIndex = 0;
        var arguments = string.Join(", ", method.Parameters.Select(p => p.IsControl
            ? $"__arg_{p.Name}" : GetUnaryPayloadMember(payload.Length, payloadIndex++)));
        var nullChecks = Enumerable.Range(0, payload.Length)
            .Where(i => !payload[i].IsValueType && !payload[i].IsNullableReference)
            .Select(i => $"        if ({GetUnaryPayloadMember(payload.Length, i)} is null) throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, \"The intercepted request contains a null argument.\");");
        var validation = string.Concat(nullChecks.Select(static line => line + "\n"));
        var call = $"impl.{EscapeIdentifier(method.Name)}({arguments})";
        if (method.IsVoid)
            call = method.ReturnsValueTask ? $"RpcGeneratedUnaryInterceptors.ReadAcknowledgementAsync({call})"
                : $"RpcGeneratedUnaryInterceptors.ReadAcknowledgementAsync(new ValueTask({call}))";
        else if (!method.ReturnsValueTask)
            call = $"new ValueTask<{response}>({call})";

        sb.AppendLine($$"""
                private readonly struct __UnaryTerminal_{{suffix}}({{model.FullName}} impl,
                    IRpcGeneratedServerBridge bridge, long requestId, RpcGeneratedEntryDeadline deadline{{controlSignature}})
                    : IRpcGeneratedUnaryTerminal<{{payloadType}}, {{response}}>
                {
                    public ValueTask<{{response}}> InvokeAsync({{payloadType}} __payload)
                    {
                        bridge.EnsureUserCodeEntry(requestId);
                        deadline.ThrowIfExpired();
                {{validation}}        return {{call}};
                    }
                }
            """);
    }
}
