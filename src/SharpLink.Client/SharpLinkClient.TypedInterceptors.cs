namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal abstract class ClientTypedRoute(ClientProxyRegistration registration, RpcMethodDescriptor method)
    {
        internal ClientProxyRegistration Registration { get; } = registration;
        internal RpcMethodDescriptor Method { get; } = method;
        internal abstract bool CanPool { get; }
    }

    internal sealed class ClientTypedRoute<TRequest, TResult> : ClientTypedRoute
    {
        private const int RetainedCapacity = 8;
        private readonly SharpLinkTypedInterceptorLease<TRequest, TResult>?[]? _untimed;
        private readonly SharpLinkTypedInterceptorLease<TRequest, TResult>?[]? _timed;
        private readonly ISharpLinkTypedInterceptor<TRequest, TResult>[] _stages;

        internal ClientTypedRoute(ClientProxyRegistration registration, RpcMethodDescriptor method,
            ISharpLinkTypedInterceptor<TRequest, TResult>[] stages) : base(registration, method)
        {
            _stages = stages;
            // Streaming terminals may still have producers/dispatchers alive when the logical
            // result is published. Keep them one-shot; only Unary owns the whole pooled tail.
            if (method.Kind == RpcMethodKind.Unary && !registration.Descriptor.ContractType.IsCollectible &&
                !typeof(TRequest).IsCollectible && !typeof(TResult).IsCollectible &&
                !Array.Exists(stages, static stage => stage.GetType().IsCollectible))
            {
                _untimed = new SharpLinkTypedInterceptorLease<TRequest, TResult>?[RetainedCapacity];
                _timed = new SharpLinkTypedInterceptorLease<TRequest, TResult>?[RetainedCapacity];
            }
        }

        internal int Count => _stages.Length;
        internal override bool CanPool => _untimed is not null;

        internal ValueTask<TResult> InvokeNode(SharpLinkTypedInterceptorLease<TRequest, TResult> owner, long version, int node)
            => _stages[node].InvokeAsync(new(owner, version, node), new(owner, version, node));

        internal TypedClientInvocation<TRequest, TResult, TTerminal> RentUntimed<TTerminal>(bool poolFrames)
            where TTerminal : struct, IClientTypedTerminal<TRequest, TResult>
            => (poolFrames ? Take(_untimed!) as TypedClientInvocation<TRequest, TResult, TTerminal> : null)
                ?? new(this);

        internal TimedTypedClientInvocation<TRequest, TResult, TTerminal> RentTimed<TTerminal>(bool poolFrames)
            where TTerminal : struct, IClientTypedTerminal<TRequest, TResult>
            => (poolFrames ? Take(_timed!) as TimedTypedClientInvocation<TRequest, TResult, TTerminal> : null)
                ?? new(this);

        private static SharpLinkTypedInterceptorLease<TRequest, TResult>? Take(
            SharpLinkTypedInterceptorLease<TRequest, TResult>?[] slots)
        {
            for (var index = 0; index < slots.Length; index++)
            {
                if (Volatile.Read(ref slots[index]) is not null &&
                    Interlocked.Exchange(ref slots[index], null) is { } invocation)
                    return invocation;
            }
            return null;
        }

        internal void Return(SharpLinkTypedInterceptorLease<TRequest, TResult> invocation, bool timed)
        {
            var slots = timed ? _timed! : _untimed!;
            for (var index = 0; index < slots.Length; index++)
            {
                if (Volatile.Read(ref slots[index]) is null &&
                    Interlocked.CompareExchange(ref slots[index], invocation, null) is null)
                    return;
            }
        }
    }

    internal interface IClientTypedTerminal<TRequest, TResult>
    {
        ValueTask<TResult> Invoke(SharpLinkClient client, RpcMethodDescriptor method, TRequest request,
            ResolvedCallControl control, CancellationToken cancellationToken);
    }

    private static ClientTypedRoute<TRequest, TResult> RequireTypedRoute<TRequest, TResult>(ClientTypedRoute route)
        => route as ClientTypedRoute<TRequest, TResult>
            ?? throw new InvalidOperationException("The typed interceptor binding does not match the generated request and result.");

    private ValueTask<TResult> InvokeClientTypedRoute<TRequest, TResult, TTerminal>(
        ClientTypedRoute<TRequest, TResult> route, TRequest request, TTerminal terminal,
        ResolvedCallControl control, CancellationToken cancellationToken, bool poolChain, bool deadlineEnforcedByOuter = false)
        where TTerminal : struct, IClientTypedTerminal<TRequest, TResult>
    {
        if (deadlineEnforcedByOuter || !control.Deadline.HasValue)
        {
            var invocation = route.RentUntimed<TTerminal>(poolChain);
            invocation.Initialize(this, request, terminal, control, cancellationToken, poolChain);
            return poolChain ? invocation.RunPooledUntimedAsync() : invocation.RunAsync();
        }

        var timed = route.RentTimed<TTerminal>(poolChain);
        timed.InitializeTimed(this, request, terminal, control, cancellationToken, poolChain);
        return poolChain ? timed.RunPooledSystemAsync() : timed.RunWithDeadlineAsync();
    }
}
