namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private static string GetStubUnaryPayloadType(RpcMethodModel method, RpcParameterModel[] payload, string suffix)
        => method.UnaryRequest?.TypeName ?? (payload.Length switch
        {
            0 => "global::SharpLink.Abstractions.RpcEmptyRequest",
            1 => payload[0].DisplayType,
            _ => $"__UnaryRequest_{suffix}"
        });

    private static string GetUnaryPayloadMember(RpcMethodModel method, int count, int index)
        => method.UnaryRequest is { } projection ? $"__payload.{EscapeIdentifier(projection.Members[index])}" :
            count == 1 ? "__payload" : $"__payload.Item{index + 1}";

    private static void AppendAutomaticUnaryRequest(StringBuilder sb, RpcMethodModel method, UnaryRequestProjectionModel request)
    {
        var payload = GetPayloadParameters(method);
        var name = request.AutomaticName!;
        sb.AppendLine($"[global::System.CodeDom.Compiler.GeneratedCode(\"{UnaryRequestGeneratorMarker}\", \"{ExecutingGeneratorVersion}\")]");
        sb.AppendLine($"public readonly struct {name}");
        sb.AppendLine("{");
        for (var i = 0; i < payload.Length; i++)
            sb.AppendLine($"    public readonly {payload[i].DisplayType} {EscapeIdentifier(request.Members[i])};");
        sb.AppendLine();
        sb.AppendLine($"    public {name}({string.Join(", ", payload.Select(static p => $"{p.DisplayType} {EscapeIdentifier(p.Name)}"))})");
        sb.AppendLine("    {");
        for (var i = 0; i < payload.Length; i++)
            sb.AppendLine($"        this.{EscapeIdentifier(request.Members[i])} = {EscapeIdentifier(payload[i].Name)};");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static void AppendUnaryClientProjection(StringBuilder sb, string requestType, RpcParameterModel[] payload,
        UnaryRequestProjectionModel? projection)
    {
        if (projection is { AutomaticName: null } explicitRequest)
        {
            // Construction and member access can run user code. Only matched
            // stages need the projection; otherwise send the original wire request.
            var projectedType = explicitRequest.TypeName;
            var constructor = string.Join(", ", explicitRequest.ConstructorOrder.Select(i => $"request.{EscapeIdentifier(payload[i].Name)}"));
            var wire = string.Join(", ", explicitRequest.Members.Select(static member => $"__payload.{EscapeIdentifier(member)}"));
            sb.AppendLine($$"""
                    public ValueTask<__Response> InterceptAsync<__Response, __Terminal>(RpcGeneratedUnaryInterceptors chain,
                        {{requestType}} request, SharpLinkUnaryCallContext context, __Terminal terminal)
                        where __Terminal : struct, IRpcGeneratedUnaryTerminal<{{requestType}}, __Response>
                        => chain.ShouldProjectClientRequest<{{projectedType}}, __Response>(context)
                            ? chain.InvokeAsync<{{projectedType}}, __Response, __UnaryProjection<__Response, __Terminal>>(
                                new {{projectedType}}({{constructor}}), context, new(terminal))
                            : terminal.InvokeAsync(request, context.Call.Metadata);

                    private readonly struct __UnaryProjection<__Response, __Terminal>(__Terminal terminal)
                        : IRpcGeneratedUnaryTerminal<{{projectedType}}, __Response>
                        where __Terminal : struct, IRpcGeneratedUnaryTerminal<{{requestType}}, __Response>
                    {
                        public ValueTask<__Response> InvokeAsync({{projectedType}} __payload, global::SharpLink.Sdk.SharpLinkMetadata? __metadata)
                            => terminal.InvokeAsync(new {{requestType}}({{wire}}), __metadata);
                    }
                """);
            return;
        }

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
                    public ValueTask<__Response> InvokeAsync({{type}} __payload, global::SharpLink.Sdk.SharpLinkMetadata? __metadata)
                        => terminal.InvokeAsync(new {{requestType}}(__payload), __metadata);
                }
            """);
    }

    private static void AppendStubUnaryInterception(StringBuilder sb, RpcMethodModel method,
        IReadOnlyDictionary<string, string> concreteCodecTypes)
    {
        var suffix = GetMethodSuffix(method);
        var payload = GetPayloadParameters(method);
        var type = GetStubUnaryPayloadType(method, payload, suffix);
        var value = method.UnaryRequest is { } projection
            ? $"new {type}({string.Join(", ", projection.ConstructorOrder.Select(i => $"arg_{payload[i].Name}"))})"
            : payload.Length switch
            {
                0 => $"default({type})",
                1 => $"arg_{payload[0].Name}",
                _ => $"new {type}({string.Join(", ", payload.Select(p => $"arg_{p.Name}"))})"
            };
        var hasInputs = method.Parameters.Any(static p => p.IsStream);
        var forwarded = method.Parameters.Where(static p => p.IsControl && !p.IsStream)
            .Select(static p => p.IsCancellationToken ? "cancellationToken" : $"arg_{p.Name}");
        if (hasInputs)
            forwarded = forwarded.Prepend("cancellationToken").Prepend("method").Prepend("this");
        var terminalArguments = string.Join(", ",
            forwarded.Prepend("entryDeadline").Prepend("requestId").Prepend("bridge").Prepend("impl"));
        var response = GetInterceptedResponseType(method);
        var hasChain = method.UnaryRequest is { AutomaticName: null }
            ? $"HasTypedCallInterceptors<{type}, {response}>(in method)"
            : GetMethodKind(method) == "Unary" ? "HasTypedInterceptors" : "HasTypedCallInterceptors(in method)";
        sb.AppendLine($"                if (entryDeadline.{hasChain} && bridge is global::SharpLink.Abstractions.Generated.IRpcGeneratedUnaryServerBridge __unary)");
        sb.AppendLine("                {");
        if (hasInputs)
        {
            sb.AppendLine("                    bridge.EnsureUserCodeEntry(requestId, entryDeadline.Snapshot);");
            sb.AppendLine("                    entryDeadline.ThrowIfExpired();");
        }
        sb.AppendLine($"                    var __typedPending = __unary.InvokeUnary<{type}, {response}, __UnaryTerminal_{suffix}>(in method, requestId, {value}, cancellationToken, in entryDeadline, new({terminalArguments}));");
        if (method.IsStreamReturn)
        {
            sb.AppendLine($"                    return entryDeadline.PumpInterceptedOutputAsync(__typedPending, bridge, requestId, {GetStubResponseCodecField(method)}, method, cancellationToken);");
        }
        else if (method.IsVoid)
        {
            sb.AppendLine("                    return RpcGeneratedUnaryInterceptors.WriteCompletionAsync(__typedPending);");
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
            if (CanPoolClientStreamStubResult(method, concreteCodecTypes))
            {
                sb.AppendLine($"                        if (__ClientStreamResultLifetime<{GetResponseType(method)}>.Poolable)");
                sb.AppendLine($"                            return __AwaitPooledClientStreamResultAsync_{suffix}(__typedPending, output!, method.ResponseNullable);");
            }
            sb.AppendLine($"                        return __AwaitValueTaskResultAsync_{suffix}(__typedPending, output!, method.ResponseNullable);");
            sb.AppendLine("                    }");
            AppendStubCompletedResponse(sb, method, "__typedPending.GetAwaiter().GetResult()");
            sb.AppendLine("                    return ValueTask.CompletedTask;");
        }
        sb.AppendLine("                }");
    }

    private static string GetInterceptedResponseType(RpcMethodModel method)
        => method.IsStreamReturn ? $"IAsyncEnumerable<{GetResponseType(method)}>"
            : method.IsVoid ? "global::SharpLink.Abstractions.SharpLinkNoResponse" : GetResponseType(method);

    private static void AppendStubUnaryTerminal(StringBuilder sb, RpcInterfaceModel model, RpcMethodModel method)
    {
        var suffix = GetMethodSuffix(method);
        var payload = GetPayloadParameters(method);
        var payloadType = GetStubUnaryPayloadType(method, payload, suffix);
        if (payload.Length > 1 && method.UnaryRequest is null)
        {
            var parameters = string.Join(", ", payload.Select((p, i) => $"{p.DisplayType} item{i + 1}"));
            sb.AppendLine($"    private readonly struct {payloadType}({parameters})");
            sb.AppendLine("    {");
            for (var i = 0; i < payload.Length; i++)
                sb.AppendLine($"        internal readonly {payload[i].DisplayType} Item{i + 1} = item{i + 1};");
            sb.AppendLine("    }");
        }
        var response = GetInterceptedResponseType(method);
        var hasInputs = method.Parameters.Any(static p => p.IsStream);
        var forwarded = method.Parameters.Where(static p => p.IsControl && !p.IsStream)
            .Select(p => $"{p.DisplayType} __arg_{p.Name}");
        if (hasInputs)
            forwarded = forwarded.Prepend("CancellationToken __entryCancellation").Prepend("RpcMethodDescriptor __method")
                .Prepend($"__Stub_{GetContractArtifactIdentity(model)} __stub");
        var controls = forwarded.ToArray();
        var controlSignature = controls.Length == 0 ? "" : ", " + string.Join(", ", controls);
        var readsUserMembers = method.UnaryRequest is { AutomaticName: null };
        string PayloadValue(int index) => readsUserMembers ? $"__value_{index}" : GetUnaryPayloadMember(method, payload.Length, index);
        var payloadIndex = 0;
        var arguments = string.Join(", ", method.Parameters.Select(p => p.IsStream
            ? $"deadline.InterceptRequestMessages(stream_{p.Name}, in __method, __entryCancellation, {(p.PayloadNullable ? "true" : "false")})"
            : p.IsControl ? $"__arg_{p.Name}" : PayloadValue(payloadIndex++)));
        var validation = new StringBuilder();
        for (var i = 0; i < payload.Length; i++)
        {
            // For an explicit request a property can have a user-defined getter. Use
            // the same value for null validation and the call, not a second getter.
            var value = PayloadValue(i);
            if (readsUserMembers)
                validation.AppendLine($"        var {value} = {GetUnaryPayloadMember(method, payload.Length, i)};");
            if (!payload[i].IsValueType && !payload[i].IsNullableReference)
                validation.AppendLine($"        if ({value} is null) throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, \"The intercepted request contains a null argument.\");");
        }
        if (hasInputs)
        {
            AppendStubInboundStreams(validation, method, intercepted: true);
            // Buffered replay can invoke a codec or observe cancellation. Recheck
            // immediately before the implementation receives the typed streams.
            validation.AppendLine("        bridge.EnsureUserCodeEntry(requestId, deadline.Snapshot);");
            validation.AppendLine("        deadline.ThrowIfExpired();");
        }
        var call = $"impl.{EscapeIdentifier(method.Name)}({arguments})";
        if (method.IsStreamReturn)
            call = $"ValueTask.FromResult<{response}>({call})";
        else if (method.IsVoid)
            call = method.ReturnsValueTask ? $"RpcGeneratedUnaryInterceptors.ReadCompletionAsync({call})"
                : $"RpcGeneratedUnaryInterceptors.ReadCompletionAsync(new ValueTask({call}))";
        else if (!method.ReturnsValueTask)
            call = $"new ValueTask<{response}>({call})";

        sb.AppendLine($$"""
                private readonly struct __UnaryTerminal_{{suffix}}({{model.FullName}} impl,
                    IRpcGeneratedServerBridge bridge, long requestId, RpcGeneratedEntryDeadline deadline{{controlSignature}})
                    : IRpcGeneratedUnaryTerminal<{{payloadType}}, {{response}}>
                {
                    public ValueTask<{{response}}> InvokeAsync({{payloadType}} __payload, global::SharpLink.Sdk.SharpLinkMetadata? __metadata)
                    {
                        bridge.EnsureUserCodeEntry(requestId);
                        deadline.ThrowIfExpired();
                {{validation.ToString().Replace("\r\n", "\n")}}        return {{call}};
                    }
                }
            """);
    }
}
