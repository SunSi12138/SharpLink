namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private readonly RpcGeneratedUnaryInterceptors? _unaryInterceptors;
    internal bool HasUnaryInterceptors => _unaryInterceptors is not null;

    private ValueTask<TResponse> InvokeConfiguredUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method,
        TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control, CancellationToken cancellationToken,
        UnaryModuleLifetime? lifetime, bool deadlineEnforcedOutside = false)
    {
        if (_unaryInterceptors is not { } chain)
            return InvokeUnaryWithOptionalRetryAsync(method, request, requestCodec, responseCodec, control, cancellationToken);

        var projection = requestCodec as IRpcGeneratedUnaryClientRequest<TRequest>;
        if (projection is null && typeof(TRequest) != typeof(RpcEmptyRequest))
            return ValueTask.FromException<TResponse>(new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                "Regenerate the local Client proxy to enable typed Unary interception."));
        if (lifetime is not null && !lifetime.TryRetain())
            return ValueTask.FromException<TResponse>(new SharpLinkException(SharpLinkErrorCode.Unavailable, "RPC module is draining."));

        var clock = _runtimeContext.TimeProvider;
        var context = new SharpLinkUnaryCallContext(method,
            new SharpLinkCallContextValue(null, null, control.Metadata, control.Deadline, clock), cancellationToken);
        var terminal = new UnaryTerminal<TRequest, TResponse>(this, method, requestCodec, responseCodec, control, cancellationToken);
        ValueTask<TResponse> physical;
        try
        {
            physical = projection is not null
                ? projection.InterceptAsync<TResponse, UnaryTerminal<TRequest, TResponse>>(chain, request, context, terminal)
                : chain.InvokeAsync<TRequest, TResponse, UnaryTerminal<TRequest, TResponse>>(request, context, terminal);
        }
        catch
        {
            lifetime?.Release();
            throw;
        }

        if (lifetime is not null)
            physical = CompleteTypedUnaryModuleAsync(physical, lifetime);
        if (!method.ResponseNullable && default(TResponse) is null)
            physical = ValidateTypedUnaryResponseAsync(physical);

        var deadline = deadlineEnforcedOutside ? default : control.Deadline;
        if (!deadline.HasValue && !cancellationToken.CanBeCanceled)
            return physical;
        // AsTask consumes the private receipt once. Its physical completion and any module
        // lease are independent of the caller's logical cancellation or timeout.
        return WaitForConfiguredUnaryAsync(physical.AsTask(), deadline, clock, control.LogicalCall, cancellationToken);
    }

    private readonly struct UnaryTerminal<TRequest, TResponse>(SharpLinkClient client, RpcMethodDescriptor method,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, ResolvedCallControl control,
        CancellationToken cancellationToken) : IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        public ValueTask<TResponse> InvokeAsync(TRequest request)
            => client.InvokeUnaryWithOptionalRetryAsync(method, request, requestCodec, responseCodec, control, cancellationToken);
    }

    private static async ValueTask<TResponse> ValidateTypedUnaryResponseAsync<TResponse>(ValueTask<TResponse> pending)
        => await pending.ConfigureAwait(false) is { } result ? result :
            throw new SharpLinkException(SharpLinkErrorCode.Internal, "A non-nullable intercepted RPC response was null.");

    private static async ValueTask<TResponse> CompleteTypedUnaryModuleAsync<TResponse>(
        ValueTask<TResponse> physical, UnaryModuleLifetime lifetime)
    {
        try { return await physical.ConfigureAwait(false); }
        finally { lifetime.Release(); }
    }

    private static async ValueTask<TResponse> WaitForConfiguredUnaryAsync<TResponse>(Task<TResponse> physical,
        RpcDeadline deadline, TimeProvider clock, ClientLogicalCallState? logical, CancellationToken cancellationToken)
    {
        try
        {
            if (!deadline.HasValue)
                return await physical.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (await SharpLinkTimer.WaitAsync(physical, deadline, clock, cancellationToken).ConfigureAwait(false))
                return await physical.ConfigureAwait(false);
            logical?.TryClaimDeadline();
            throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
        }
        catch
        {
            // The Task has sole ownership of the original source; observe a late fault even
            // if the user no longer awaits this logical invocation.
            if (!physical.IsCompletedSuccessfully)
                _ = ObserveConfiguredUnaryAsync(physical);
            throw;
        }
    }

    private static async Task ObserveConfiguredUnaryAsync(Task physical)
    {
        try { await physical.ConfigureAwait(false); }
        catch { }
    }
}

internal sealed class UnaryModuleLifetime(SharpLinkDynamicModuleLease lease, CancellationTokenSource? linked)
{
    private int _references = 1;

    internal bool TryRetain()
    {
        var count = Volatile.Read(ref _references);
        while (count != 0)
        {
            var observed = Interlocked.CompareExchange(ref _references, count + 1, count);
            if (count == observed)
                return true;
            count = observed;
        }
        return false;
    }

    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            linked?.Dispose();
            lease.Dispose();
        }
    }
}
