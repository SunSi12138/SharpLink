namespace SharpLink;

/// <summary>Proposed publication identity and target inventory. Revisions are scoped to the publisher epoch.</summary>
public sealed record RpcPromotionOffer(Guid OperationId, Guid PublisherEpoch, Guid RegistrationId,
    long Revision, IReadOnlyList<long> Contracts);

/// <summary>Local publication and remote recovery are independent. Local retirement remains observable after disconnect.</summary>
public sealed record RpcPromotionResult(Guid OperationId, ChangeReceipt Local, RpcPromotionOffer Remote,
    bool PeerReady, SharpLinkErrorCode? RecoveryError);

internal sealed record PromotionTarget(RpcPromotionOffer Offer, byte[][] Views, long[] Generations)
{
    internal byte[] Encode() => PeerFrame.Encode(writer =>
    {
        writer.Write(Offer.OperationId.ToByteArray());
        writer.Write(Offer.PublisherEpoch.ToByteArray());
        writer.Write(Offer.RegistrationId.ToByteArray());
        writer.Write(Offer.Revision);
        writer.Write(Views.Length);
        for (var i = 0; i < Views.Length; i++)
        {
            writer.Write(Generations[i]);
            writer.Write(Views[i].Length);
            writer.Write(Views[i]);
        }
    });

    internal static PromotionTarget Decode(byte[] payload, int maximum)
    {
        using var reader = PeerFrame.Decode(payload);
        var operation = new Guid(reader.ReadBytes(16));
        var epoch = new Guid(reader.ReadBytes(16));
        var registration = new Guid(reader.ReadBytes(16));
        var revision = reader.ReadInt64();
        var count = reader.ReadInt32();
        if (count <= 0 || count > maximum || count > payload.Length / 48 || revision <= 0 ||
            operation == Guid.Empty || epoch == Guid.Empty || registration == Guid.Empty) throw PeerFrame.Protocol();
        var unique = new HashSet<long>();
        var ids = new long[count];
        var views = new byte[count][];
        var generations = new long[count];
        for (int i = 0; i < count; i++)
        {
            generations[i] = reader.ReadInt64();
            if (generations[i] <= 0) throw PeerFrame.Protocol();
            var size = reader.ReadInt32();
            if (size < 44 || size > payload.Length - reader.BaseStream.Position) throw PeerFrame.Protocol();
            views[i] = reader.ReadBytes(size);
            using var view = PeerFrame.Decode(views[i]);
            ids[i] = view.ReadInt64();
            if (!unique.Add(ids[i])) throw PeerFrame.Protocol();
            view.BaseStream.Position = 24;
            if (view.ReadInt32() * 16L != size - 28) throw PeerFrame.Protocol();
        }
        PeerFrame.Finish(reader);
        return new(new(operation, epoch, registration, revision, Array.AsReadOnly(ids)), views, generations);
    }
}

public sealed partial class SharpLinkNode
{
    internal void VerifyCommittedTarget(PeerSession session, RpcRollout rollout, PromotionTarget target)
    {
        var now = SampleExpiryClock(session);
        lock (_gate)
        {
            var offer = target.Offer;
            var owner = rollout.Owner;
            if (_state != NodeState.Running || !session.IsActiveAt(now) || PublisherEpoch != offer.PublisherEpoch ||
                owner.RegistrationId != offer.RegistrationId || owner.Revision != offer.Revision + 1 ||
                owner.Primary.Count != offer.Contracts.Count || !Visible(owner, session.EndpointName, session.Authentication, now))
                throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "Promotion ownership changed.");
            for (var i = 0; i < offer.Contracts.Count; i++)
            {
                var id = offer.Contracts[i];
                if (_directory.GetValueOrDefault(id) != owner || owner.Primary.GetValueOrDefault(id)?.Generation != target.Generations[i])
                    throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "Promotion generation changed.");
            }
        }
    }

    internal PromotionTarget Offer(PeerSession session, RpcRollout rollout, Guid operation, long expectedRevision)
    {
        var now = SampleExpiryClock(session);
        lock (_gate)
        {
            var owner = rollout.Owner;
            if (owner.Node != this || owner.Rollout != rollout || owner.Version != expectedRevision ||
                owner.Staged == null || !session.IsActiveAt(now))
                throw Conflict();
            if (!Visible(owner, session.EndpointName, session.Authentication, now) ||
                !owner.Staged.Values.All(service =>
                    service.Contract.Methods.All(method => owner.Exposure.Permits(method.Name, session.Authentication))))
                throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Promotion is outside the permitted scope.");
            var offer = new RpcPromotionOffer(operation, PublisherEpoch, owner.RegistrationId, expectedRevision,
                Array.AsReadOnly(owner.Staged.Keys.ToArray()));
            return new(offer, owner.Staged.Values.Select(generation => new ContractView(generation.Contract.ContractId,
                generation.StagedOwnerHash, generation.Contract.Methods).Encode()).ToArray(),
                owner.Staged.Values.Select(generation => generation.Generation).ToArray());
        }
    }
}

public sealed partial class PeerSession
{
    private sealed class Coordination(RpcRollout rollout, PromotionTarget local, PromotionTarget? remote)
    {
        internal readonly bool Initiator = remote == null;
        internal readonly RpcRollout Rollout = rollout;
        internal readonly PromotionTarget Local = local;
        internal volatile PromotionTarget? Remote = remote;
        // 0 = proposed, 1 = applying, 2 = ready for the peer's verification Bind.
        internal int Committed;

        internal bool CanVerify(byte[] view, long generation, long revision)
        {
            if (Volatile.Read(ref Committed) != 2 || revision != Local.Offer.Revision + 1) return false;
            for (var i = 0; i < Local.Views.Length; ++i)
                if (Local.Generations[i] == generation && view.AsSpan().SequenceEqual(Local.Views[i])) return true;
            return false;
        }
    }

    private Coordination? _coordination;
    private Func<PeerSession, RpcPromotionOffer, CancellationToken, ValueTask<RpcRollout?>>? _approve;
    private bool _canCoordinate;

    private void EnsureBusinessAllowed(long contract)
    {
        var pending = Volatile.Read(ref _coordination);
        if (pending != null && (pending.Local.Offer.Contracts.Contains(contract) ||
            pending.Remote?.Offer.Contracts.Contains(contract) == true))
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Coordinated promotion is in progress.");
    }

    /// <summary>Promotes two explicitly staged registrations on this session after remote approval.
    /// A failure after local publication returns a receipt and closes the unreconciled session.</summary>
    public async ValueTask<RpcPromotionResult> PromoteTogetherAsync(RpcRollout rollout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rollout);
        cancellationToken.ThrowIfCancellationRequested();
        // Both session expiry and deadline setup can call the application's clock.
        var expectedRevision = rollout.Revision;
        using var control = BeginControl();
        // ControlWork is a graceful-drain barrier. A disconnect can detach
        // the session before a custom deadline timer finishes disposing.
        using var lifetime = ReferenceEquals(_node.Clock, TimeProvider.System) ? null : _node.HoldProducer();
        if (!IsActive) throw Unavailable();
        if (!_canCoordinate) throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "The peer has not enabled coordinated promotion.");
        // The deadline must preserve the first cause across a nested exchange.
        // A custom timer's cleanup must not replace an already published receipt.
        using var linked = new DeadlineCancellation(_node.Limits.HandshakeTimeout, _node.Clock, cancellationToken, _closed.Token);
        var op = Guid.NewGuid();
        var local = _node.Offer(this, rollout, op, expectedRevision);
        var pending = new Coordination(rollout, local, null);
        if (Interlocked.CompareExchange(ref _coordination, pending, null) != null)
            throw new SharpLinkException(SharpLinkErrorCode.Aborted, "Another coordination is active.");
        ChangeReceipt? receipt = null;
        try
        {
            var accepted = await QueryAsync(10, local.Encode(), linked.Token).ConfigureAwait(false);
            var remote = PromotionTarget.Decode(accepted, _node.Limits.MaxRoutes);
            if (remote.Offer.OperationId != op) throw PeerFrame.Protocol();
            pending.Remote = remote;
            if (!IsActive) throw Unavailable();
            receipt = _node.CommitCoordinated(this, rollout, local, remote, linked.Token, cancellationToken);
            Volatile.Write(ref pending.Committed, 2);
            await QueryAsync(11, accepted, linked.Token).ConfigureAwait(false);
            await VerifyPromotionAsync(remote, linked.Token).ConfigureAwait(false);
            _node.VerifyCommittedTarget(this, rollout, local);
            await QueryAsync(12, op.ToByteArray(), linked.Token).ConfigureAwait(false);
            _node.VerifyCommittedTarget(this, rollout, local);
            _node.ConfirmCoordinated(op);
            return new(op, receipt, remote.Offer, true, null);
        }
        catch (Exception error)
        {
            // A refusal is definitive. Any ambiguous partial commit requires
            // a new handshake against the latest inventory on each side.
            if (receipt == null && error is SharpLinkException { Code: SharpLinkErrorCode.AuthorizationDenied }) throw;
            if (receipt == null && pending.Remote == null && error is SharpLinkException
                {
                    Code: SharpLinkErrorCode.ResourceExhausted,
                    DetailCode: SharpLinkErrorDetails.ResourceExhausted.PendingRequestCapacity or
                        SharpLinkErrorDetails.ResourceExhausted.PerConnectionCallCapacity or
                        SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity
                }) throw;
            Abort();
            if (receipt == null)
            {
                // The proposal has a private deadline. Only translate its
                // cancellation before the local publication becomes irrevocable.
                if (error is OperationCanceledException canceled && canceled.CancellationToken == linked.Token)
                {
                    if (linked.TimedOut) throw Deadline();
                    if (linked.StoppedByOwner) throw Unavailable();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                throw;
            }
            var code = error is SharpLinkException rpc ? rpc.Code :
                linked.TimedOut ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.Unavailable;
            return new(op, receipt, pending.Remote!.Offer, false, code);
        }
        finally { Interlocked.CompareExchange(ref _coordination, null, pending); }
    }

    private async ValueTask<byte[]> CoordinateAsync(ushort op, byte[] payload)
    {
        if (_approve == null) throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Coordination disabled.");
        using var tail = _node.HoldProducer();
        using var linked = new DeadlineCancellation(_node.Limits.HandshakeTimeout, _node.Clock, _closed.Token);
        if (op == 10)
        {
            var proposal = PromotionTarget.Decode(payload, _node.Limits.MaxRoutes);
            var rollout = await _approve(this, proposal.Offer, linked.Token).ConfigureAwait(false);
            if (rollout == null)
                throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Promotion declined.");
            var expectedRevision = rollout.Revision;
            linked.Token.ThrowIfCancellationRequested();
            var local = _node.Offer(this, rollout, proposal.Offer.OperationId, expectedRevision);
            var encoded = local.Encode();
            // Do not install a proposal whose approval can never reach the peer.
            if (encoded.Length > _writer.MaxBodySize(PeerOp.Control) - 14) throw PeerWriter.Capacity();
            // Offer can reenter application clock code after approval.
            linked.Token.ThrowIfCancellationRequested();
            _closed.Token.ThrowIfCancellationRequested();
            var candidate = new Coordination(rollout, local, proposal);
            if (Interlocked.CompareExchange(ref _coordination, candidate, null) != null)
                throw new SharpLinkException(SharpLinkErrorCode.Aborted, "Another coordination is active.");
            _ = ExpireCoordinationAsync(candidate);
            return encoded;
        }
        var pending = Volatile.Read(ref _coordination);
        if (pending == null || pending.Initiator || pending.Remote is not { } remote) throw PeerFrame.Protocol();
        if (op == 11)
        {
            if (!payload.AsSpan().SequenceEqual(pending.Local.Encode()) ||
                Interlocked.CompareExchange(ref pending.Committed, 1, 0) != 0) throw PeerFrame.Protocol();
            _node.UpdateRollout(pending.Rollout, pending.Local.Offer.Revision, null, true, linked.Token, _closed.Token);
            await VerifyPromotionAsync(remote, linked.Token).ConfigureAwait(false);
            _node.VerifyCommittedTarget(this, pending.Rollout, pending.Local);
            Volatile.Write(ref pending.Committed, 2);
            return [];
        }
        if (Volatile.Read(ref pending.Committed) != 2 ||
            !payload.AsSpan().SequenceEqual(pending.Local.Offer.OperationId.ToByteArray())) throw PeerFrame.Protocol();
        _node.VerifyCommittedTarget(this, pending.Rollout, pending.Local);
        Interlocked.CompareExchange(ref _coordination, null, pending);
        return [];
    }

    private async Task ExpireCoordinationAsync(Coordination pending)
    {
        try { await Task.Delay(_node.Limits.HandshakeTimeout, _node.Clock, _closed.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (ReferenceEquals(Volatile.Read(ref _coordination), pending)) Abort();
    }

    private async Task VerifyPromotionAsync(PromotionTarget target, CancellationToken token)
    {
        foreach (var bytes in target.Views)
        {
            var result = await ExchangeAsync(false, bytes, token).ConfigureAwait(false);
            using var view = PeerFrame.Decode(bytes);
            using var reply = PeerFrame.Decode(result);
            view.BaseStream.Position = 24;
            var count = view.ReadInt32();
            var routes = new ulong[count];
            for (var i = 0; i < count; i++)
            {
                if (view.ReadInt64() != reply.ReadInt64() || view.ReadUInt64() != reply.ReadUInt64())
                    throw PeerFrame.Protocol();
                routes[i] = reply.ReadUInt64();
                if (routes[i] >> 24 == 0 || (routes[i] & 0xFFFFFF) == 0) throw PeerFrame.Protocol();
            }
            PeerFrame.Finish(reply);
            var flush = _writer.SendWhenReady(PeerOp.Release, _origin, 0, checked(routes.Length * 8),
                () => PeerFrame.Encode(writer =>
                {
                    foreach (var route in routes) writer.Write(route);
                }));
            await PeerWriter.WaitForFlushAsync(flush, token).ConfigureAwait(false);
        }
    }
}
