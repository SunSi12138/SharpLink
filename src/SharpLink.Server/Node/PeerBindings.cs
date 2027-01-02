namespace SharpLink;

internal record ContractView(long Id, RpcHash128 Hash, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> Methods)
{
    internal byte[] Encode() => PeerFrame.Encode(writer =>
    {
        writer.Write(Id);
        writer.Write(Hash.High);
        writer.Write(Hash.Low);
        writer.Write(Methods.Count);
        foreach (var method in Methods)
        {
            writer.Write(method.MethodId);
            writer.Write(method.SignatureHash);
        }
        if (this is RoutedContractView routed) routed.Selection.Write(writer);
    });
}

internal sealed record RoutedContractView(long Id, RpcHash128 Hash, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> Methods,
    RpcGenerationSelection Selection) : ContractView(Id, Hash, Methods);

internal sealed record BoundRoutes(PeerSession Session, Dictionary<long, ulong> Routes)
{
    internal volatile bool Retired;

    internal void RequireAll(ContractView view)
    {
        if (Routes.Count != view.Methods.Count)
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Required method access denied.");
    }
}

public sealed partial class PeerSession
{
    private PeerFrame CreateBindingResponse(PeerFrame frame, bool negotiating = false)
    {
        try
        {
            if (!negotiating && !IsActive) throw Unavailable();
            if (!CanReceive) throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "Inbound calls are disabled.");
            using var reader = PeerFrame.Decode(frame.Body);
            var contract = reader.ReadInt64();
            var hash = new RpcHash128(reader.ReadUInt64(), reader.ReadUInt64());
            var count = reader.ReadInt32();
            if (count < 1 || count > _node.Limits.MaxRoutes || (long)count * 16 > frame.Body.Length - 28)
                throw PeerFrame.Protocol();
            var suffix = frame.Body.AsSpan(28 + 16 * count);
            if (negotiating && !suffix.IsEmpty) throw PeerFrame.Protocol();
            var selection = suffix.IsEmpty ? null : RpcGenerationSelection.Read(suffix);
            var (service, exposure, revision) = _node.Select(this, contract, selection, schema: !hash.IsEmpty);
            if (PortableOnly && !service.Portable)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Contract lacks portable schema proof.");
            if (!hash.IsEmpty && hash != service.Manifest.RpcAssemblyHash)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Contract owner changed.");
            var methods = new Dictionary<long, ulong>();
            var denied = new HashSet<long>();
            for (var i = 0; i < count; ++i)
            {
                var method = reader.ReadInt64();
                var signature = reader.ReadUInt64();
                var descriptor = service.Contract.Methods.FirstOrDefault(m => m.MethodId == method);
                if (descriptor == null || !service.Accepts(descriptor, signature, hash) || !methods.TryAdd(method, signature))
                    throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Unknown method signature.");
                if (!exposure.Permits(descriptor.Name, Authentication)) denied.Add(method);
            }
            if (denied.Count == count || (negotiating || !hash.IsEmpty) && denied.Count > 0)
                throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Method access denied.");
            // A denied method still has a slot in the reply. A successful
            // BindAck must fit before we allocate or recycle any routes.
            if (24L * count + 8 > _writer.MaxBodySize(PeerOp.BindAck)) throw PeerWriter.Capacity();
            return _node.GrantRoutes(this, service, revision, weight =>
            {
                // A schema Bind may be byte-for-byte identical on both generations.
                // Only a verification of the committed target can bypass the freeze.
                var pending = Volatile.Read(ref _coordination);
                if (pending != null && !pending.CanVerify(frame.Body, service.Generation, revision))
                    EnsureBusinessAllowed(contract);
                lock (_bindings)
                {
                    if (Routes.Count + count - denied.Count > _node.Limits.MaxRoutes ||
                        _lastSlot + (uint)Math.Max(0, count - Reusable.Count) > 0xFFFFFF)
                        throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Route capacity exhausted.");
                    var reply = PeerFrame.Encode(writer =>
                    {
                        foreach (var (method, signature) in methods)
                        {
                            ulong route = 0;
                            if (!denied.Contains(method))
                            {
                                route = Reusable.TryPop(out var recycled) ? recycled : (1UL << 24) | ++_lastSlot;
                                Routes.Add(route, (contract, service.Generation, service.Methods[method].Descriptor));
                            }
                            writer.Write(method);
                            writer.Write(signature);
                            writer.Write(route);
                        }
                    });
                    if (negotiating) (_provisionalGrants ??= []).Add((contract, service.Generation, weight));
                    return new(PeerOp.BindAck, Remote, frame.Id, PeerFrame.Result(null, reply));
                }
            });
        }
        catch (Exception error) { return new(PeerOp.BindAck, Remote, frame.Id, PeerFrame.Result(error)); }
    }

    internal async Task<PeerSession> VerifyRequiredAsync(Type[] required, CancellationToken token)
    {
        var verified = new BoundRoutes[required.Length];
        for (var i = 0; i < required.Length; i++)
        {
            var (contract, _) = _node.ResolveContract(required[i]);
            var view = new ContractView(contract.ContractId, default, contract.Methods);
            verified[i] = await RequireBindingAsync(view, token).ConfigureAwait(false);
        }
        var now = _node.SampleExpiryClock(this);
        lock (_bindings)
        {
            token.ThrowIfCancellationRequested();
            if (_node.State != NodeState.Running || !IsActiveAt(now) || verified.Any(binding => binding.Retired))
                throw Unavailable();
            return this;
        }
    }

    internal async Task<BoundRoutes> RequireBindingAsync(ContractView view, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pending = Bind(view);
        try
        {
            var binding = await pending.WaitAsync(token).ConfigureAwait(false);
            binding.RequireAll(view);
            return binding;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Cancellation belongs only to this observer. Other proxies may
            // still need the shared grant or the peer's rejection.
            _ = ObserveLateReplyAsync(pending);
            throw;
        }

        static async Task ObserveLateReplyAsync(Task<BoundRoutes> bind)
        {
            try { await bind.ConfigureAwait(false); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceInformation("Withdrawn binding observer: {0}", error.GetType().Name);
            }
        }
    }

    internal Task<BoundRoutes> Bind(ContractView contract)
    {
        var bytes = contract.Encode();
        var key = (contract.Id, Convert.ToBase64String(bytes));
        var now = _node.SampleExpiryClock(this);
        TaskCompletionSource? start = null;
        Task<BoundRoutes> ready;
        lock (_bindings)
        {
            if (_node.State != NodeState.Running || !IsActiveAt(now)) throw Unavailable();
            if (!CanInvoke) throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "The peer disabled inbound calls.");
            if (_prepared.TryGetValue(key, out var pending) && !pending.Ready.IsFaulted && !pending.Ready.IsCanceled)
                return pending.Ready;
            if (_prepared.Count >= _node.Limits.MaxRoutes && !_prepared.ContainsKey(key))
            {
                // Rejected generation selectors hold no routes and must not crowd out a later valid binding.
                foreach (var failed in _prepared.Where(x => x.Value.Ready.IsFaulted || x.Value.Ready.IsCanceled).Select(x => x.Key).ToArray())
                    _prepared.Remove(failed);
                if (_prepared.Count >= _node.Limits.MaxRoutes)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Binding table full.");
            }
            // Publish a stable view even while the acknowledgement is in flight.
            // Retirement can then happen before any waiter observes a grant.
            var view = new BoundRoutes(this, []);
            // ExchangeAsync can synchronously enter an application clock, including
            // CreateTimer on a non-expiring session. Publish one shared task first.
            if (!ReferenceEquals(_node.Clock, TimeProvider.System)) start = new();
            ready = BindCoreAsync(view, start?.Task);
            _prepared[key] = (view, ready);
        }
        start?.SetResult();
        return ready;

        async Task<BoundRoutes> BindCoreAsync(BoundRoutes binding, Task? begin)
        {
            if (begin != null) await begin.ConfigureAwait(false);
            var response = await ExchangeAsync(false, bytes, _closed.Token).ConfigureAwait(false);
            var sampled = _node.SampleExpiryClock(this);
            if (_node.State != NodeState.Running || !IsActiveAt(sampled)) throw Unavailable();
            ReadBinding(contract, response, binding);
            // Schema channels bind an exact, already projected discovery view.
            // Generated proxies can still use a partially authorized interface.
            if (!contract.Hash.IsEmpty && binding.Routes.Count != contract.Methods.Count)
            {
                await ReleaseAsync(binding).ConfigureAwait(false);
                binding.RequireAll(contract);
            }
            return binding;
        }
    }

    private static void ReadBinding(ContractView contract, byte[] response, BoundRoutes result)
    {
        // A success acknowledgement must contain a complete triple for
        // every method, including methods denied by a zero route. Reject a
        // truncated grant before exposing any entries or reader exceptions.
        if (response.Length != 3L * sizeof(long) * contract.Methods.Count) throw PeerFrame.Protocol();
        using var reader = PeerFrame.Decode(response);
        foreach (var method in contract.Methods)
        {
            if (reader.ReadInt64() != method.MethodId || reader.ReadUInt64() != method.SignatureHash)
                throw PeerFrame.Protocol();
            var route = reader.ReadUInt64();
            if (route == 0) continue;
            if ((route >> 24) == 0 || (route & 0xFFFFFF) == 0) throw PeerFrame.Protocol();
            result.Routes.Add(method.MethodId, route);
        }
        PeerFrame.Finish(reader);
        if (result.Routes.Count == 0) throw PeerFrame.Protocol();
    }

    /// <summary>Releases cached routes for a generated contract. Existing executions retain their own leases.</summary>
    public async ValueTask ReleaseBindingsAsync<T>(CancellationToken cancellationToken = default) where T : IService
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (contract, _) = _node.ResolveContract(typeof(T));
        Task<BoundRoutes>[] pending;
        lock (_bindings)
        {
            pending = _prepared.Where(entry => entry.Key.Contract == contract.ContractId).Select(entry => entry.Value.Ready).ToArray();
            Forget(contract.ContractId, releasePending: false);
        }
        foreach (var item in pending)
            await ReleaseWhenReadyAsync(item).ConfigureAwait(false);
    }

    private async Task ReleaseWhenReadyAsync(Task<BoundRoutes> item)
    {
        BoundRoutes bound;
        try { bound = await item.ConfigureAwait(false); }
        catch (Exception) when (item.IsFaulted || item.IsCanceled) { return; }
        await ReleaseAsync(bound).ConfigureAwait(false);
    }

    private Task ReleaseAsync(BoundRoutes bound) =>
        _writer.SendWhenReady(PeerOp.Release, _origin, 0, checked(8 * bound.Routes.Count),
            () => PeerFrame.Encode(writer =>
            {
                foreach (var route in bound.Routes.Values) writer.Write(route);
            }));

    private void RetireBinding(BoundRoutes binding)
    {
        lock (_bindings)
        {
            if (binding.Retired) return;
            foreach (var (key, pending) in _prepared)
            {
                if (!ReferenceEquals(pending.View, binding)) continue;
                _prepared.Remove(key);
                binding.Retired = true;
                // Enqueue Release before another Bind can reuse this cache key.
                // A forwarded retirement may leave the peer's own routes live.
                try { _ = ObserveControlAsync(ReleaseAsync(binding)); }
                catch { Abort(); }
                break;
            }
        }
    }

    private void Forget(long contract, bool releasePending = true)
    {
        lock (_bindings)
        {
            foreach (var key in _prepared.Keys.Where(x => x.Contract == contract).ToArray())
            {
                var old = _prepared[key];
                _prepared.Remove(key);
                old.View.Retired = true;
                // Invalidate revoked the publisher's previous routes. A later
                // BindAck can grant slots from its replacement generation.
                // The reader must keep running to receive that acknowledgement.
                if (releasePending && !old.Ready.IsCompletedSuccessfully)
                    _ = ObserveControlAsync(ReleaseWhenReadyAsync(old.Ready));
            }
        }
    }

    // 0 idle, 1 checking expiry, 2 a catalog signal is due. At most one
    // worker per session can be inside the application clock at a time.
    private int _catalogSignal;

    private void SignalCatalog()
    {
        if (Authentication?.ExpiresAt == null || ReferenceEquals(_node.Clock, TimeProvider.System))
        {
            if (Authentication?.IsExpiredOn(_node.Clock) != true) SendCatalogSignal();
            return;
        }
        // A custom clock may reenter registration or throw. Never call it
        // during the catalog commit. Coalesce pending notifications, not
        // route invalidations, which must be ordered with the current swap.
        if (Interlocked.Exchange(ref _catalogSignal, 2) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static peer => peer.CheckCatalogSignal(), this, preferLocal: false);
    }

    private void CheckCatalogSignal()
    {
        try
        {
            // A clock callback can outlive transport shutdown. Disposal must
            // wait for it, but the peer's drain must not depend on its return.
            using var lifetime = _node.TryHoldProducer();
            if (lifetime == null) return;
            do
            {
                Interlocked.Exchange(ref _catalogSignal, 1);
                if (!IsActive) continue;
                // IsActive may have blocked in the clock after reading Active.
                // Serialize the final enqueue with the GoAway boundary.
                lock (_send)
                    if (_state == PeerSessionState.Active && !_closed.IsCancellationRequested) SendCatalogSignal();
            }
            while (Interlocked.CompareExchange(ref _catalogSignal, 0, 1) != 1);
        }
        catch { Abort(); }
    }

    private void SendCatalogSignal() => ControlSend(new(PeerOp.Invalidate, Remote, 0, new byte[8]));

    internal void Invalidate(long[] contracts, bool signalCatalog = false)
    {
        lock (_bindings)
        {
            if (signalCatalog && WatchingCatalog) SignalCatalog();
            if (!CanReceive) return;
            foreach (var contract in contracts)
            {
                var stale = Routes.Where(x => x.Value.Contract == contract).Select(x => x.Key).ToArray();
                if (stale.Length == 0) continue;
                foreach (var key in stale) ReleaseRoute(key);
                ControlSend(new(PeerOp.Invalidate, Remote, 0, PeerFrame.Encode(w => w.Write(contract))));
            }
        }
    }
}
