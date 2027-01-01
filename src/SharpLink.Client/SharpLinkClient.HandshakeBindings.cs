namespace SharpLink.Client;

public sealed partial class SharpLinkClientBuilder
{
    private readonly Dictionary<Type, bool> _declaredContracts = [];
    private bool _implicitContractBindingDisabled;

    /// <summary>
    /// Omits implicit static contracts from every handshake. Explicitly registered and required
    /// contracts still bind before readiness. Other contracts can bind on their first call.
    /// </summary>
    public SharpLinkClientBuilder DisableImplicitContractBinding()
    {
        Configure(() => _implicitContractBindingDisabled = true);
        return this;
    }

    /// <summary>
    /// Requests this generated contract on every connection. A missing optional service
    /// does not prevent connection. Explicit declarations replace automatic discovery.
    /// </summary>
    public SharpLinkClientBuilder RegisterContract<TContract>() where TContract : IService
    {
        Configure(() => _declaredContracts.TryAdd(typeof(TContract), false));
        return this;
    }

    /// <summary>
    /// Requires this generated contract on every physical connection before it becomes ready.
    /// Missing or incompatible services fail the connection with FailedPrecondition.
    /// </summary>
    public SharpLinkClientBuilder RequireContract<TContract>() where TContract : IService
    {
        Configure(() => _declaredContracts[typeof(TContract)] = true);
        return this;
    }
}

internal sealed partial class SharpLinkClient
{
    private readonly bool _implicitHandshakeBindings;
    private HandshakeBinding[] _handshakeBindings;

    // A strict handle opts its own registration out of future implicit offers.
    // Never retract a grant shared with another handle or weaken an explicit
    // builder declaration. Each dial retains its snapshot through overflow.
    private void ExcludeImplicitContract(ClientProxyRegistration registration)
    {
        if (!_implicitHandshakeBindings || registration.Module is not null)
            return;
        var id = registration.Descriptor.ContractId;
        lock (_stateGate)
        {
            var current = _handshakeBindings;
            for (var i = 0; i < current.Length; i++)
            {
                if (current[i].Bind.Contract != id)
                    continue;
                var next = new HandshakeBinding[current.Length - 1];
                current.AsSpan(0, i).CopyTo(next);
                current.AsSpan(i + 1).CopyTo(next.AsSpan(i));
                Volatile.Write(ref _handshakeBindings, next);
                return;
            }
        }
    }

    private static HandshakeBinding[] BuildHandshakeBindings(ClientRuntimeComposition composition)
    {
        var declarations = composition.DeclaredContracts;
        var proxies = composition.StaticProxies;
        if (declarations.Length == 0 && !composition.ImplicitContractBindingDisabled)
        {
            declarations = proxies.Values
                .Where(static registration => !registration.AssemblyFingerprint.IsEmpty)
                .OrderBy(static registration => registration.Descriptor.ContractId)
                .Select(static registration => new KeyValuePair<Type, bool>(registration.Descriptor.ContractType, false))
                .ToArray();
        }

        // Reserve the first slots for required contracts. Repeated declarations
        // coalesce at the builder, and an optional declaration cannot weaken one.
        var bindings = new HandshakeBinding[declarations.Length];
        var index = 0;
        foreach (var (contract, required) in declarations.OrderByDescending(static declaration => declaration.Value))
        {
            if (!proxies.TryGetValue(contract, out var registration) || registration.AssemblyFingerprint.IsEmpty)
                throw new InvalidOperationException($"No generated contract with a wire identity is registered for '{contract}'.");
            var descriptor = registration.Descriptor;
            var methods = new HandshakeMethod[descriptor.Methods.Count];
            for (var i = 0; i < methods.Length; i++)
            {
                var method = descriptor.Methods[i];
                methods[i] = new(method.MethodId, method.NativeBinding);
            }
            bindings[index++] = new(new(descriptor.ContractId, registration.AssemblyFingerprint, default), methods, required);
        }
        return bindings;
    }

    private HandshakeOffer CreateHandshakeOffer(RpcSession session, in ProtocolV2HandshakeRequest request,
        out HandshakeBinding[] declarations)
    {
        declarations = Volatile.Read(ref _handshakeBindings);
        var maximum = _protocolOptions.MaxHandshakeBindEntries;
        // Negotiation has not happened yet. Spend only the known common budget,
        // including authentication and the worst successful reply. Never retry
        // a rejected handshake or silently change the advertised frame limit.
        var bootstrapLimit = Math.Min(request.MaxFramePayloadBytes,
            _protocolOptions.KnownPeerHandshakeFramePayloadBytes);
        var available = bootstrapLimit - ProtocolV2PayloadCodec.GetRequestBytes(request) -
            HandshakeOffer.PrefixBytes;
        var responseBytes = bootstrapLimit - ProtocolV2PayloadCodec.GetResponseBytes(null) -
            SharpLinkCompressionProfile.MaxAsciiBytes - sizeof(ushort);
        var budget = new HandshakeBudget(maximum, available, responseBytes);
        if (_implicitHandshakeBindings && maximum != 0 && declarations.Length > 1 &&
            session.ReverseTransport?.Physical.PeerContracts is { Length: > 0 } advertised)
            declarations = PreferReverseContracts(declarations, advertised, ref budget);

        // The same per-dial snapshot supplies both the desired prefix and the overflow suffix.
        foreach (var item in declarations.AsSpan(budget.Count))
            if (!budget.TryTake(item)) break;
        var exposed = session.GetPeerContractSummary();
        var exposedCount = Math.Min(exposed.Length, Math.Min(maximum - budget.Count,
            Math.Max(budget.Available, 0) / ContractBindingWire.BindBytes));
        return new(declarations.AsMemory(0, budget.Count), exposed.AsMemory(0, exposedCount));
    }

    private struct HandshakeBudget(int maximum, int available, int responseBytes)
    {
        private readonly int _maximum = maximum;
        private int _remainingMethods = maximum;
        private int _responseBytes = responseBytes;
        internal int Available = available;
        internal int Count;

        internal bool TryTake(in HandshakeBinding item)
        {
            if (Count == _maximum || item.Methods.Length > _remainingMethods ||
                item.RequestBytes > Available || item.ResponseBytes > _responseBytes)
                return false;
            Available -= item.RequestBytes;
            _responseBytes -= item.ResponseBytes;
            _remainingMethods -= item.Methods.Length;
            Count++;
            return true;
        }
    }

    // Only the listener's reverse client has an authenticated physical offer. The summary
    // is allowed to be incomplete. It can reorder optional local declarations, never add
    // one, supply methods or replace verification of the independent reverse handshake.
    private static HandshakeBinding[] PreferReverseContracts(HandshakeBinding[] declarations,
        ReadOnlySpan<ContractBind> advertised, ref HandshakeBudget budget)
    {
        var exact = new BindingIdentitySet<(long, RpcHash128)>();
        foreach (var hint in advertised)
            exact.Add((hint.Contract, hint.Hash));

        // All three variable costs grow with method count. Smallest first prevents a
        // large contract from blocking a whole group of callbacks on a tight budget.
        HandshakeBinding[]? ordered = null;
        var selected = new BindingIdentitySet<long>();
        foreach (var item in declarations.Where(d => exact.Contains((d.Bind.Contract, d.Bind.Hash)))
                     .OrderBy(static d => d.Methods.Length))
        {
            if (!budget.TryTake(item)) break;
            ordered ??= new HandshakeBinding[declarations.Length];
            ordered[budget.Count - 1] = item;
            selected.Add(item.Bind.Contract);
        }
        if (ordered is null) return declarations;

        var next = budget.Count;
        foreach (var item in declarations)
            if (!selected.Contains(item.Bind.Contract))
                ordered[next++] = item;
        return ordered;
    }

    private static void VerifyHandshakeResults(ReadOnlySpan<HandshakeBinding> desired,
        ReadOnlySpan<ContractBindAck> bindings)
    {
        if (bindings.IsEmpty)
        {
            // A peer with no piggyback support may still serve optional calls via Bind.
            foreach (var item in desired)
                if (item.Required)
                    throw item.RequiredFailure(ContractBindStatus.Unavailable);
            return;
        }
        if (bindings.Length != desired.Length)
            throw CreateProtocolViolationException("Handshake binding count does not match the offer.");
        for (var i = 0; i < desired.Length; i++)
            desired[i].Verify(bindings[i]);
    }

    // Only a validated reverse GoAway can transfer shutdown to the physical
    // listener. An unrelated handshake failure can carry the same wire code.
    private sealed class ReverseBootstrapGoAwayException(SharpLinkException reason)
        : SharpLinkException(reason.Code, reason.DetailCode, reason.Message);

    private async Task BindOverflowAsync(RpcSession session, ProtocolV2ContractManifest manifest,
        HandshakeBinding[] declarations, int start, CancellationToken ct)
    {
        // This session is negotiated, but not in the ready pool. Only this
        // continuation owns its reader. A window never straddles the required
        // and optional groups or bypasses the per-frame checks.
        HandshakeBinding[]? batch = null;
        var hasOverflowGrants = false;
        var windowed = (session.NegotiatedCapabilities & ProtocolV2Capabilities.BootstrapBindWindow) != 0;
        for (var i = start; i < declarations.Length; i++)
        {
            var item = declarations[i];
            if (!item.Required && !manifest.Contracts.ContainsKey(item.Bind.Contract))
                continue;
            // Only standalone Bind uses the ordinary queue. The remote side
            // checks its own send capacity before granting any routes.
            if (!ContractBindingWire.FitsColdBind(item.Methods.Length, session.NormalFramePayloadCapacity) ||
                item.ResponseBytes > session.NegotiatedMaxFramePayloadBytes)
            {
                if (item.Required)
                    throw item.RequiredFailure(ContractBindStatus.Full);
                continue;
            }
            if (windowed && i + 1 < declarations.Length)
            {
                batch ??= new HandshakeBinding[RpcSession.BootstrapBindWindow.MaxCount];
                var count = CollectBootstrapWindow(declarations, i, manifest, batch, session, out var end);
                if (count >= 2)
                {
                    var window = new RpcSession.BootstrapBindWindow(session, batch.AsMemory(0, count));
                    await window.RunAsync(ReadOverflowReplyAsync, ct, _logger).ConfigureAwait(false);
                    hasOverflowGrants = true;
                    i = end - 1;
                    continue;
                }
            }
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, session.LifetimeToken);
            var pending = session.PrepareContractBindingAsync(item.Bind with { Methods = item.Methods },
                budget.Token, logger: _logger);
            if (!pending.IsCompleted)
            {
                try
                {
                    await ReadOverflowReplyAsync(session, budget.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    await budget.CancelAsync().ConfigureAwait(false);
                    await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (error is ReverseBootstrapGoAwayException && session.ReverseTransport is { } reverse)
                    {
                        if (session.PublishedFailure is { } failure)
                            throw failure;
                        // The reader and sender have both released the Bind. Disposing
                        // this unpublished client would also close the shared socket.
                        reverse.NotifyGoAway();
                        await reverse.DrainAsync(reverse.Physical.LifetimeToken).ConfigureAwait(false);
                    }
                    throw;
                }
            }
            var ack = await pending.ConfigureAwait(false);
            item.Verify(ack);
            if (ack.Status == ContractBindStatus.Bound)
            {
                session.MarkHandshakeBinding(ack);
                hasOverflowGrants = true;
            }
        }
        // The prefix, serial Bind replies and all windows share one slot
        // space. Check only surviving grants, once, before publication.
        if (hasOverflowGrants && declarations.Length > 1)
            session.ValidateBootstrapGrants(ct);
    }

    private void VerifyRequiredHandshakeBindings(RpcSession session, HandshakeBinding[] declarations)
    {
        if (declarations.Length == 0 || !declarations[0].Required)
            return;

        // Withdrawal can follow a successful grant and precede its invalidation.
        // Overflow may have consumed a newer manifest. Only check presence here,
        // since method-compatible grants can span different assembly fingerprints.
        ProtocolV2ContractManifest? manifest;
        lock (_remoteContractManifestGate)
            _remoteContractManifests.TryGetValue(session, out manifest);
        foreach (var item in declarations)
        {
            if (!item.Required)
                break;
            if (!session.TryCaptureHandshakeRoute(item.Bind.Contract, item.Bind.Hash, out _))
                throw item.RequiredFailure(ContractBindStatus.Superseded);
            if (manifest is not null && !manifest.Contracts.ContainsKey(item.Bind.Contract))
                throw item.RequiredFailure(ContractBindStatus.Missing);
        }
    }

    private static int CollectBootstrapWindow(HandshakeBinding[] declarations, int start,
        ProtocolV2ContractManifest manifest, HandshakeBinding[] batch, RpcSession session, out int end)
    {
        var count = 0;
        var requestBytes = 0;
        var replyBytes = 0;
        var capacity = session.NormalFramePayloadCapacity;
        for (end = start; end < declarations.Length && count < batch.Length; end++)
        {
            var item = declarations[end];
            if (item.Required != declarations[start].Required)
                break;
            if (!item.Required && !manifest.Contracts.ContainsKey(item.Bind.Contract))
                continue;
            if (!ContractBindingWire.FitsColdBind(item.Methods.Length, capacity) ||
                item.ResponseBytes > session.NegotiatedMaxFramePayloadBytes)
                break;
            requestBytes += ProtocolV3Constants.HeaderBytes + ContractBindingWire.BindBytes + item.Methods.Length * 16;
            replyBytes += ProtocolV3Constants.HeaderBytes + item.ResponseBytes;
            if (requestBytes > RpcSession.BootstrapBindWindow.MaxBytesPerDirection ||
                replyBytes > RpcSession.BootstrapBindWindow.MaxBytesPerDirection)
                break;
            batch[count++] = item;
        }
        return count;
    }

    private SharpLinkException ReadBootstrapGoAway(RpcSession session, ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload)
    {
        var accepted = ReadGoAwayBound(payload);
        if (accepted != 0 && (session.NegotiatedCapabilities & ProtocolV2Capabilities.GoAwayRequestBound) != 0)
            throw CreateProtocolViolationException("GoAway acknowledged a request before client readiness.");
        var error = ProtocolV2PayloadCodec.ReadError(payload.Slice(sizeof(ulong)),
            flags | ProtocolV2FrameFlags.Error, _protocolOptions.MaxErrorMessageBytes);
        return new SharpLinkException(error.Code, error.DetailCode, error.Message);
    }

    private async Task ReadOverflowReplyAsync(RpcSession session, CancellationToken ct,
        RpcSession.BootstrapBindWindow? window = null)
    {
        var reader = session.Input;
        while (true)
        {
            var read = await reader.ReadAsync(ct).ConfigureAwait(false);
            var buffer = read.Buffer;
            var received = false;
            try
            {
                while (session.TryReadInboundFrame(ref buffer, _protocolOptions, out var header, out var payload))
                {
                    SharpLinkTelemetry.RecordReceivedBytes(ProtocolV3Constants.HeaderBytes + payload.Length);
                    session.MarkActive();
                    session.EnsureInboundFrameAllowed(header.Type);
                    switch (header.Type)
                    {
                        case ContractBindingWire.BindAck:
                            if (window is null)
                                session.OnContractBindAck(header.RequestId, payload);
                            else
                                window.Receive(header.RequestId, payload, ct);
                            received = true;
                            return;
                        case ContractBindingWire.InventoryQuery or ContractBindingWire.Coordination:
                            await HandleServerVersionControlAsync(session, header, payload, ct).ConfigureAwait(false);
                            break;
                        case ContractBindingWire.Invalidated:
                            session.OnPreparedBindingInvalidated(payload);
                            break;
                        case ProtocolV2FrameType.ContractManifest:
                            PublishRemoteContractManifest(session, ProtocolV2ContractManifestCodec.Read(payload, _protocolOptions));
                            break;
                        case ProtocolV2FrameType.Ping:
                            await session.SendPongWithBackpressureAsync(ReadMonotonicTimestamp(payload), ct)
                                .ConfigureAwait(false);
                            break;
                        case ProtocolV2FrameType.GoAway:
                            var reason = ReadBootstrapGoAway(session, header.Flags, payload);
                            // Reverse transports only negotiate serial Bind. Keep
                            // standalone clients and their window failure path intact.
                            if (window is not null || session.ReverseTransport is null)
                                throw reason;
                            // Retire the outstanding Bind before canceling its budget.
                            // Otherwise an ambiguous send faults the physical session.
                            session.ObserveVersionGoAway();
                            session.MarkDraining();
                            throw new ReverseBootstrapGoAwayException(reason);
                        default:
                            throw CreateProtocolViolationException("Unexpected frame while awaiting a handshake overflow Bind.");
                    }
                }
                if (read.IsCompleted || read.IsCanceled)
                    throw CreateConnectionClosedException("Connection closed during handshake binding.");
            }
            finally
            {
                reader.AdvanceTo(buffer.Start, received ? buffer.Start : buffer.End);
            }
        }
    }
}
