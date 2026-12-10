namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // Test-only handshake used to order lifecycle races without relying on lock waiter fairness.
    private Action? _replacementStateGateEnteredForTesting = null;

    public void ReplaceInterceptors(IEnumerable<ISharpLinkClientInterceptor> interceptors)
    {
        var candidate = ClientInterceptorGeneration.Create(CreateInterceptorSnapshot(interceptors));
        var result = TryPublishInterceptorGeneration(_ => candidate, typed: false, legacyConnectionState: true);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message);
    }

    internal ClientTypedRoute BindTypedInterceptors<TContract, TRequest, TResult>(
        SharpLinkTypedMethod<TRequest, TResult> method,
        IEnumerable<ISharpLinkTypedInterceptor<TRequest, TResult>> interceptors) where TContract : IService
    {
        var registration = _assemblyRegistry.ResolveNStudyLocalRegistration(typeof(TContract));
        return CreateTypedRoute(registration, method, interceptors)
            ?? throw new ArgumentException("A typed route must have at least one stage.", nameof(interceptors));
    }

    internal SharpLinkRuntimeConfigurationUpdateResult TryReplaceTypedInterceptorsCore<TRequest, TResult>(
        RpcLocalContract localContract, SharpLinkTypedMethod<TRequest, TResult> method,
        IEnumerable<ISharpLinkTypedInterceptor<TRequest, TResult>> interceptors)
    {
        ArgumentNullException.ThrowIfNull(localContract);
        var registration = _assemblyRegistry.ResolveNStudyLocalContract(localContract);
        var route = CreateTypedRoute(registration, method, interceptors);
        return TryPublishInterceptorGeneration(
            current => current.WithTypedRoute(registration, method.Descriptor.MethodId, route), typed: true);
    }

    private static ClientTypedRoute? CreateTypedRoute<TRequest, TResult>(ClientProxyRegistration registration,
        SharpLinkTypedMethod<TRequest, TResult> method, IEnumerable<ISharpLinkTypedInterceptor<TRequest, TResult>> interceptors)
    {
        ArgumentNullException.ThrowIfNull(interceptors);
        if (!method.IsInitialized || !MatchesTypedResult<TResult>(method.Descriptor))
            throw new ArgumentException("The typed result does not match the generated method shape.", nameof(method));

        // Matching wire facts are not an identity check across assembly load contexts.
        // Validate even an empty sequence before it can clear this registration's route.
        if (!ReferenceEquals(method.ContractType, registration.Descriptor.ContractType) ||
            !registration.Descriptor.Methods.Any(candidate => candidate.Invocation == method.Descriptor))
            throw new ArgumentException("The binding does not belong to this local contract registration.", nameof(method));

        var stages = interceptors.ToArray();
        if (Array.Exists(stages, static stage => stage is null))
            throw new ArgumentException("A typed route cannot contain null stages.", nameof(interceptors));

        return stages.Length == 0 ? null : new ClientTypedRoute<TRequest, TResult>(registration, method.Descriptor, stages);
    }

    private static bool MatchesTypedResult<TResult>(RpcMethodDescriptor method)
    {
        var result = typeof(TResult);
        return method.Kind switch
        {
            RpcMethodKind.Unary or RpcMethodKind.ClientStreaming =>
                method.HasResponsePayload || result == typeof(SharpLinkTypedNoResult),
            RpcMethodKind.OneWay => result == typeof(SharpLinkTypedNoResult),
            RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming =>
                result.IsGenericType && result.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>),
            _ => false
        };
    }

    internal SharpLinkRuntimeConfigurationUpdateResult TryReplaceTypedInterceptors(IEnumerable<ClientTypedRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var candidate = ClientInterceptorGeneration.CreateTyped(routes);
        return TryPublishInterceptorGeneration(_ => candidate, typed: true);
    }

    private SharpLinkRuntimeConfigurationUpdateResult TryPublishInterceptorGeneration(
        Func<ClientInterceptorGeneration, ClientInterceptorGeneration> createCandidate, bool typed, bool legacyConnectionState = false)
    {
        lock (_stateGate)
        {
            Volatile.Read(ref _replacementStateGateEnteredForTesting)?.Invoke();
            lock (_readinessGate)
            {
                var state = State;
                if (legacyConnectionState
                    ? Volatile.Read(ref _stopStarted) != 0 || state is SharpLinkConnectionState.Draining or
                        SharpLinkConnectionState.Stopped or SharpLinkConnectionState.Faulted
                    : IsRuntimeConfigurationPublicationClosed(state))
                    return LifecycleClosed($"Client state '{state}' does not accept runtime interceptor replacement.");

                // The outer legacy chain and explicit typed routes publish as one generation.
                // Replacing one layer must never erase the other or open a policy gap.
                var current = CaptureInterceptorGenerationForInvocation();
                var candidate = createCandidate(current);
                var next = typed ? current.WithTypedRoutesFrom(candidate) : candidate.WithTypedRoutesFrom(current);
                Volatile.Write(ref _clientInterceptorGeneration, next);
                return SharpLinkRuntimeConfigurationUpdateResult.Success();
            }
        }
    }

    private static ISharpLinkClientInterceptor[] CreateInterceptorSnapshot(
        IEnumerable<ISharpLinkClientInterceptor> interceptors)
    {
        ArgumentNullException.ThrowIfNull(interceptors);
        var candidate = interceptors.ToArray();
        for (var index = 0; index < candidate.Length; index++)
        {
            if (candidate[index] is null)
            {
                throw new ArgumentException(
                    "The interceptor sequence cannot contain null elements.",
                    nameof(interceptors));
            }
        }
        return candidate.Length == 0 ? Array.Empty<ISharpLinkClientInterceptor>() : candidate;
    }
}
