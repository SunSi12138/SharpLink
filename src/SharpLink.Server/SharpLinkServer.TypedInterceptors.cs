namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    internal SharpLinkRuntimeConfigurationUpdateResult TryReplaceTypedInterceptorsCore<TRequest, TResult>(
        SharpLinkTypedMethod<TRequest, TResult> method,
        IEnumerable<ISharpLinkTypedInterceptor<TRequest, TResult>> interceptors)
    {
        if (!method.IsInitialized)
            throw new ArgumentException("Use a method binding from the generated RPC contract.", nameof(method));
        ArgumentNullException.ThrowIfNull(interceptors);
        var key = method.Descriptor.ContractId;
        var original = Volatile.Read(ref _services).GetValueOrDefault(key)?.NStudyTarget;
        var stages = interceptors.ToArray();
        if (Array.Exists(stages, static stage => stage is null))
            throw new ArgumentException("The interceptor sequence cannot contain null elements.", nameof(interceptors));

        // An enumerable running application code cannot carry an update across
        // a replacement. The service and policy publish under the same lock.
        lock (_registryGate)
        {
            var state = CurrentState;
            if (_lifecycle.HasStopStarted || IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Server state '{state}' does not accept typed interceptor replacement.");

            var registration = _services.GetValueOrDefault(key);
            if (registration?.NStudyTarget != original || registration is { AcceptsCalls: false })
                return PublicationConflict("The service registration changed or started draining.");
            if (registration is null)
                return SharpLinkRuntimeConfigurationUpdateResult.Failure(
                    SharpLinkRuntimeConfigurationUpdateFailureCode.CandidateRejected,
                    "Register the service before configuring its typed interceptor stages.");

            var contract = method.ContractType;
            if (((contract is not null || registration.HasModule) && contract != registration.ContractType) ||
                !registration.TryGetNStudyMethod(method.Descriptor.MethodId, out var facts) ||
                facts.Descriptor != method.Descriptor)
                return SharpLinkRuntimeConfigurationUpdateResult.Failure(
                    SharpLinkRuntimeConfigurationUpdateFailureCode.CandidateRejected,
                    "Use the generated method binding of the active service registration.");

            RpcGeneratedMethodExecutor? executor = null;
            if (stages.Length != 0)
            {
                executor = facts.SupportsTypedInterception
                    ? new TypedExecutor(registration.GetNStudyExecutor(facts.ExecutorSlot),
                        new ServerTypedInterceptorRoute<TRequest, TResult>(method, stages)).Invoke
                    : RejectRequiredTypedExecutor;
            }
            registration.SetTypedExecutor(method.Descriptor.MethodId, executor);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }

    private static void RequireReplacementTypedPolicies(ServiceRegistration[] previous,
        IReadOnlyDictionary<long, ServiceRegistration> services, SharpLinkDynamicModule newModule)
    {
        foreach (var old in previous)
            if (services.TryGetValue(old.Stub.InterfaceHash, out var current) && ReferenceEquals(current.Module, newModule))
                current.RequireReplacementTypedExecutors(old, RejectRequiredTypedExecutor);
    }

    // This executor still runs inside any configured legacy authorization.
    private static ValueTask RejectRequiredTypedExecutor(object service, IRpcGeneratedServerBridge bridge,
        in RpcMethodDescriptor method, long requestId, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output,
        CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        => ValueTask.FromException(new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
            "This generated service does not provide the required typed interceptor binding."));

    private sealed class TypedExecutor(RpcGeneratedMethodExecutor execute, ServerTypedInterceptorRoute route)
    {
        internal ValueTask Invoke(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output,
            CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        {
            var captured = entryDeadline.WithServerTypedRoute(route);
            return execute(service, bridge, in method, requestId, arguments, output, cancellationToken, in captured);
        }
    }

    internal static bool TryInvokeTypedInterceptors<TRequest, TResult, TTerminal>(
        ServerGeneratedBridge bridge, in SharpLinkTypedMethod<TRequest, TResult> method, long requestId,
        object service, TRequest request, CancellationToken cancellationToken,
        in RpcGeneratedEntryDeadline entryDeadline, TTerminal terminal, out ValueTask<TResult> result)
        where TTerminal : struct, IRpcGeneratedTypedTerminal<TRequest, TResult>
    {
        var configured = entryDeadline.ServerTypedRoute;
        if (configured is null)
        {
            if (method.ContextMode == SharpLinkTypedContextMode.Explicit && SharpLinkCallContext.Current is not null)
            {
                // Legacy middleware or dispatch can still own an ambient snapshot. Invoke the
                // bare service under Explicit and return its receipt through the generated
                // typed writer, which applies the same policy to deferred output enumeration.
                result = StartExplicitTerminal<TRequest, TResult, TTerminal>(
                    service, request, entryDeadline.GetCallContextValue(), cancellationToken, terminal).GetAwaiter().GetResult();
                return true;
            }

            result = default;
            return false;
        }

        if (configured is not ServerTypedInterceptorRoute<TRequest, TResult> route ||
            route.Method.Descriptor != method.Descriptor || route.Method.ContextMode != method.ContextMode)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                "The typed interceptor binding does not match this generated method.");

        var context = entryDeadline.GetCallContextValue();
        var ambient = method.ContextMode == SharpLinkTypedContextMode.Ambient
            ? SharpLinkCallContext.Current ?? throw new InvalidOperationException("The typed method requires its ambient call context.")
            : null;
        var facts = new SharpLinkTypedCallFacts(method.Descriptor, context, cancellationToken);
        result = route.RunAsync(bridge, requestId, service, request, in facts, ambient, terminal);
        return true;
    }

#pragma warning disable CS1998 // Synchronous entry preserves the caller's ExecutionContext.
    private static async ValueTask<ValueTask<TResult>> StartExplicitTerminal<TRequest, TResult, TTerminal>(
        object service, TRequest request, SharpLinkCallContextValue context, CancellationToken cancellationToken, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedTypedTerminal<TRequest, TResult>
    {
        using var scope = SharpLinkCallContext.Push(null);
        return terminal.Invoke(service, request, context, cancellationToken);
    }
#pragma warning restore CS1998
}
