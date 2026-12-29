namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    public T GetProxy<T>() where T : IService => CreateProxy<T>().Service;

    public async ValueTask WaitForContractsReadyAsync(IReadOnlyList<Type> contracts, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contracts);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, SharpLinkTimer.MaximumDelay);
        cancellationToken.ThrowIfCancellationRequested();
        EnsurePreparedFactoryAvailable();
        var clock = _runtimeContext.TimeProvider;
        var deadline = RpcDeadline.Create(timeout, clock);
        var types = new Type[contracts.Count];
        for (var i = 0; i < types.Length; i++)
        {
            types[i] = contracts[i] ?? throw new ArgumentException("A contract type is required.", nameof(contracts));
            _ = _assemblyRegistry.ResolvePreparedLocalRegistration(types[i]);
        }
        if (types.Length == 0)
            return;

        using var timer = new CancellationTokenSource(deadline.GetRemaining(clock), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, cancellationToken);
        try
        {
            await WaitForReadinessAsync(1, linked.Token).ConfigureAwait(false);
            while (true)
            {
                // Capture before sampling local registrations, topology and advertisements.
                // A replacement may keep both the contract IDs and ready counts unchanged.
                var changed = Volatile.Read(ref _remoteContractChanged).Task;
                linked.Token.ThrowIfCancellationRequested();
                if (deadline.IsExpired(clock))
                    throw CreateDeadlineExceededException();
                var result = await PrepareContractGroupAsync(types, deadline, linked.Token).ConfigureAwait(false);
                if (result == GroupReadiness.Ready)
                    return;
                if (result == GroupReadiness.Wait)
                    await changed.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested)
        {
            throw CreateDeadlineExceededException();
        }
    }

    internal partial class PreparedContractSite
    {
        private readonly PreparedBindingSite _coldSite;
        internal bool WaitForReconnect { get; init; }

        // Called once when a server stream or duplex call reaches the transport.
        // Keep the original logical budget and interceptor snapshot. After dispatch
        // the pending call and its streams remain owned by the selected connection.
        internal bool TryResolveOutputSite(ref ResolvedCallControl control)
        {
            if (ReadPreparedForCall() is not { } ready || !ready.HasLiveRoute())
                return false;
            control = control with { PreparedSite = ready };
            return true;
        }

        internal virtual ValueTask<PreparedBindingSite> BindForCallAsync(RpcDeadline deadline, CancellationToken cancellationToken)
            => WaitForReconnect
                ? BindAcrossReconnectAsync(deadline, cancellationToken)
                : BindOnceAsync(deadline, cancellationToken);

        private async ValueTask<PreparedBindingSite> BindOnceAsync(RpcDeadline deadline, CancellationToken cancellationToken)
        {
            // Prepare owns the single in-flight operation. The waiter keeps this call's
            // absolute deadline, while the operation has a separate session budget.
            _ = await PrepareAsync(RpcSession.ContractBindingTimeout, cancellationToken, null,
                callDeadline: deadline, forCall: true).ConfigureAwait(false);
            if (_autoPrepareNewConnections)
                _client.EnableAutomaticPreparation(_registration);
            return ReadPreparedForCall() ?? throw PreparedBindingSite.Unavailable();
        }
    }

    private static async ValueTask<ResolvedCallControl> BindForDispatchAsync(
        ResolvedCallControl control, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureLogicalCallProgress(control);
        try
        {
            var prepared = await control.SiteForDispatch.AutoBind!
                .BindForCallAsync(control.Deadline, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            EnsureLogicalCallProgress(control);
            return control with { PreparedSite = prepared };
        }
        catch (Exception error)
        {
            throw ArbitrateLogicalCallFailure(control, error);
        }
    }

    // Only the cold terminal crosses these asynchronous boundaries. Local interceptor
    // results and calls with a live route do not start or wait on a Bind.
    private async ValueTask<TResponse> BindAndInvokeUnaryAsync<TRequest, TResponse>(
        RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec, ResolvedCallControl control,
        CancellationToken cancellationToken, RpcMetricIdentity? metricIdentity)
    {
        control = await BindForDispatchAsync(control, cancellationToken).ConfigureAwait(false);
        return await InvokeUnaryWithOptionalRetryAsync(method, request, requestCodec, responseCodec,
            control, cancellationToken, metricIdentity).ConfigureAwait(false);
    }

    private async ValueTask BindAndInvokeOneWayAsync<TRequest, TStreams>(
        RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec, TStreams streams,
        ResolvedCallControl control, CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        control = await BindForDispatchAsync(control, cancellationToken).ConfigureAwait(false);
        await InvokeOneWayTransportAsync(method, request, requestCodec, streams, control, cancellationToken)
            .ConfigureAwait(false);
    }

    private ValueTask<TResponse> InvokeClientStreamingTransportAsync<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec, TStreams streams, ResolvedCallControl control,
        CancellationToken cancellationToken) where TStreams : struct, IRpcClientStreamWriter
        => control.SiteForDispatch.AutoBind is null
            ? InvokeBoundClientStreamingAsync(method, request, requestCodec, responseCodec, streams, control, cancellationToken)
            : BindAndUploadAsync(method, request, requestCodec, responseCodec, streams, control, cancellationToken);

    private async ValueTask<TResponse> BindAndUploadAsync<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec, TStreams streams, ResolvedCallControl control,
        CancellationToken cancellationToken) where TStreams : struct, IRpcClientStreamWriter
    {
        control = await BindForDispatchAsync(control, cancellationToken).ConfigureAwait(false);
        return await InvokeBoundClientStreamingAsync(method, request, requestCodec, responseCodec,
            streams, control, cancellationToken).ConfigureAwait(false);
    }

    // A compiler-generated async iterator cannot be disposed during a pending
    // MoveNext. Keep startup cancellable, then hand all reads and close directly
    // to the normal dispatcher, which already handles concurrent disposal.
    private sealed class OnDemandOutput<TRequest, TResponse, TStreams>(
        SharpLinkClient client, RpcMethodDescriptor method, TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        TStreams streams, ResolvedCallControl control, CancellationToken callToken)
        : IAsyncEnumerable<TResponse>, IAsyncEnumerator<TResponse>
        where TStreams : struct, IRpcClientStreamWriter
    {
        private readonly Lock _gate = new();
        private CancellationTokenSource? _wait;
        private Task<bool>? _opening;
        private IAsyncEnumerator<TResponse>? _inner;
        private bool _closed;

        public IAsyncEnumerator<TResponse> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_wait is not null)
                    throw new InvalidOperationException("A logical RPC stream can only be enumerated once.");
                _wait = CancellationTokenSource.CreateLinkedTokenSource(callToken, cancellationToken);
                return this;
            }
        }

        public TResponse Current => _inner!.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            lock (_gate)
            {
                if (_closed)
                    return ValueTask.FromResult(false);
                if (_inner is not null)
                    return _inner.MoveNextAsync();
                if (_opening is not null)
                    throw new InvalidOperationException("A stream read is already pending.");
                _opening = OpenAndReadAsync(_wait!.Token);
                return new ValueTask<bool>(_opening);
            }
        }

        private async Task<bool> OpenAndReadAsync(CancellationToken token)
        {
            var ready = await BindForDispatchAsync(control, token).ConfigureAwait(false);
            ValueTask<bool> read;
            lock (_gate)
            {
                if (_closed)
                    throw new OperationCanceledException(token);
                token.ThrowIfCancellationRequested();
                var source = method.HasClientStreams
                    ? client.InvokeDuplexStreamingTransport(method, request, requestCodec, responseCodec,
                        streams, ready, token)
                    : client.InvokeServerStreamingTransport(method, request, requestCodec, responseCodec, ready, token);
                streams = default;
                request = default!;
                _inner = source.GetAsyncEnumerator(token);
                read = _inner.MoveNextAsync();
            }
            return await read.ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            IAsyncEnumerator<TResponse>? inner;
            Task? opening;
            lock (_gate)
            {
                if (_closed)
                    return;
                _closed = true;
                inner = _inner;
                opening = _opening;
                streams = default;
                request = default!;
            }

            try
            {
                if (inner is not null)
                    await inner.DisposeAsync().ConfigureAwait(false);
                else if (opening is not null)
                {
                    _wait!.Cancel();
                    // The original reader observes its cancellation or binding error.
                    await opening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            finally { _wait?.Dispose(); }
        }
    }
}
