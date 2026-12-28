using System.Runtime.CompilerServices;

namespace SharpLink.Runtime;

/// <summary>
/// Eliminates mandatory manual <c>PrepareAsync</c> on Protocol v3 sessions (RFC-001 §4.2):
/// bound hot paths resolve via a single lock-free <see cref="Volatile.Read{T}"/> with zero allocations,
/// while concurrent cold-path first calls coalesce into one single-flight bind operation with
/// independent per-caller cancellation and deadlines.
/// </summary>
internal sealed class CoalescedRouteBinder
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, InFlightBind> _inFlight = new();
    private volatile Dictionary<long, RpcRouteId[]> _published = new();

    private sealed class InFlightBind
    {
        public readonly TaskCompletionSource<RpcRouteId[]> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Pre-populates routes discovered via zero-RTT Protocol v3 handshake piggyback binding.
    /// </summary>
    public void PublishBoundRoutes(long contractId, RpcRouteId[] routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        lock (_gate)
        {
            var next = new Dictionary<long, RpcRouteId[]>(_published)
            {
                [contractId] = routes
            };
            _published = next;
            _inFlight.Remove(contractId);
        }
    }

    /// <summary>
    /// Invalidates cached routes for <paramref name="contractId"/> (e.g. after server generation retirement),
    /// allowing the next call to transparently re-bind on the cold path.
    /// </summary>
    public void Invalidate(long contractId)
    {
        lock (_gate)
        {
            // Detach even a first bind with no cache entry. Its callback must never
            // republish the retired generation or remove a replacement operation.
            _inFlight.Remove(contractId);
            if (!_published.ContainsKey(contractId))
                return;
            var next = new Dictionary<long, RpcRouteId[]>(_published);
            next.Remove(contractId);
            _published = next;
        }
    }

    /// <summary>
    /// Zero-allocation hot-path lookup for an already-bound contract method slot.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetRoute(long contractId, int methodSlot, out RpcRouteId routeId)
    {
        if (_published.TryGetValue(contractId, out var routes) &&
            (uint)methodSlot < (uint)routes.Length)
        {
            var candidate = routes[methodSlot];
            if (candidate.IsValid)
            {
                routeId = candidate;
                return true;
            }
        }

        routeId = default;
        return false;
    }

    /// <summary>
    /// Ensures <paramref name="contractId"/> is bound on this session, coalescing concurrent
    /// cold-path callers into a single in-flight bind without allowing one caller's cancellation
    /// to abort sibling waiters.
    /// </summary>
    public ValueTask<RpcRouteId> EnsureRouteAsync(
        long contractId,
        int methodSlot,
        Func<CancellationToken, ValueTask<RpcRouteId[]>> bindTransportCall,
        CancellationToken callerToken = default,
        CancellationToken sessionToken = default)
    {
        if (TryGetRoute(contractId, methodSlot, out var fast))
            return ValueTask.FromResult(fast);

        return EnsureRouteSlowAsync(contractId, methodSlot, bindTransportCall, callerToken, sessionToken);
    }

    private async ValueTask<RpcRouteId> EnsureRouteSlowAsync(
        long contractId,
        int methodSlot,
        Func<CancellationToken, ValueTask<RpcRouteId[]>> bindTransportCall,
        CancellationToken callerToken,
        CancellationToken sessionToken)
    {
        ArgumentNullException.ThrowIfNull(bindTransportCall);
        callerToken.ThrowIfCancellationRequested();

        InFlightBind shared;
        var isLeader = false;
        lock (_gate)
        {
            if (_published.TryGetValue(contractId, out var existing) &&
                (uint)methodSlot < (uint)existing.Length &&
                existing[methodSlot].IsValid)
            {
                return existing[methodSlot];
            }

            if (!_inFlight.TryGetValue(contractId, out shared!))
            {
                shared = new InFlightBind();
                _inFlight[contractId] = shared;
                isLeader = true;
            }
        }

        if (isLeader)
            _ = ExecuteSharedBindAsync(contractId, shared, bindTransportCall, sessionToken);

        // Wait on the shared bind with ONLY this caller's cancellation token;
        // canceling one caller never aborts the shared transport bind for peers.
        var routes = await shared.Completion.Task.WaitAsync(callerToken).ConfigureAwait(false);
        if ((uint)methodSlot >= (uint)routes.Length || !routes[methodSlot].IsValid)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.Unimplemented,
                $"Contract {contractId} did not bind valid route for method slot {methodSlot}.");
        }
        return routes[methodSlot];
    }

    private async Task ExecuteSharedBindAsync(
        long contractId,
        InFlightBind shared,
        Func<CancellationToken, ValueTask<RpcRouteId[]>> bindTransportCall,
        CancellationToken sessionToken)
    {
        try
        {
            var routes = await bindTransportCall(sessionToken).ConfigureAwait(false);
            if (routes is null)
                throw new InvalidOperationException("Contract bind callback returned null route table.");

            lock (_gate)
            {
                if (_inFlight.TryGetValue(contractId, out var current) && ReferenceEquals(shared, current))
                {
                    var next = new Dictionary<long, RpcRouteId[]>(_published)
                    {
                        [contractId] = routes
                    };
                    _published = next;
                    _inFlight.Remove(contractId);
                }
                else if (_published.TryGetValue(contractId, out var replacement))
                {
                    routes = replacement;
                }
                else
                {
                    throw new SharpLinkException(SharpLinkErrorCode.Unavailable,
                        $"Contract {contractId} was invalidated during binding.");
                }
            }

            shared.Completion.TrySetResult(routes);
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(contractId, out var current) && ReferenceEquals(shared, current))
                    _inFlight.Remove(contractId);
            }

            shared.Completion.TrySetException(error);
        }
    }
}
