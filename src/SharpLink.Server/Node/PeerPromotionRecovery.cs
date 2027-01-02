using System.Buffers.Binary;

namespace SharpLink;

// Keep only value identities across disconnects. A pending operation must
// never root a rollout, a generated manifest, a session or a collectible ALC.
internal sealed record PromotionInventory(Guid Operation, Guid Epoch, Guid Registration, long Revision,
    IReadOnlyList<long> Contracts, long[] Generations)
{
    internal static PromotionInventory Expected(PromotionTarget target)
    {
        var offer = target.Offer;
        if (offer.Revision == long.MaxValue) throw PeerFrame.Protocol();
        return new(offer.OperationId, offer.PublisherEpoch, offer.RegistrationId,
            offer.Revision + 1, offer.Contracts, target.Generations);
    }

    internal byte[] Encode() => PeerFrame.Encode(writer =>
    {
        writer.Write(Operation.ToByteArray());
        writer.Write(Epoch.ToByteArray());
        writer.Write(Registration.ToByteArray());
        writer.Write(Revision);
        writer.Write(Contracts.Count);
        for (int i = 0; i < Contracts.Count; i++)
        {
            writer.Write(Contracts[i]);
            writer.Write(Generations[i]);
        }
    });

    internal static PromotionInventory Decode(byte[] bytes, int limit)
    {
        if (bytes.Length < 76) throw PeerFrame.Protocol();
        using var reader = PeerFrame.Decode(bytes);
        var operation = new Guid(reader.ReadBytes(16));
        var epoch = new Guid(reader.ReadBytes(16));
        var registration = new Guid(reader.ReadBytes(16));
        var revision = reader.ReadInt64();
        var count = reader.ReadInt32();
        if (operation == Guid.Empty || epoch == Guid.Empty || registration == Guid.Empty || revision <= 1 ||
            count < 1 || count > limit || 60L + count * 16L != bytes.Length) throw PeerFrame.Protocol();
        var seen = new HashSet<long>();
        var ids = new long[count];
        var generations = new long[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = reader.ReadInt64();
            generations[i] = reader.ReadInt64();
            if (!seen.Add(ids[i]) || generations[i] <= 0) throw PeerFrame.Protocol();
        }
        return new(operation, epoch, registration, revision, ids, generations);
    }
}

internal sealed record PromotionRecovery(string Endpoint, string? Subject, string? Tenant,
    PromotionInventory Local, PromotionInventory Remote)
{
    internal bool Matches(PeerSession peer) => Endpoint == peer.EndpointName && peer.Authentication is { } auth &&
        Subject == auth.Subject && Tenant == auth.TenantId;
}

public sealed partial class SharpLinkNode
{
    // Bounded across reconnects, including an uncooperative or departed peer.
    private readonly List<PromotionRecovery> _recoveries = [];

    internal ChangeReceipt CommitCoordinated(PeerSession peer, RpcRollout rollout,
        PromotionTarget local, PromotionTarget remote, CancellationToken token, CancellationToken caller)
    {
        var identity = peer.Authentication ?? throw PeerFrame.Protocol();
        var item = new PromotionRecovery(peer.EndpointName, identity.Subject, identity.TenantId,
            PromotionInventory.Expected(local), PromotionInventory.Expected(remote));
        token.ThrowIfCancellationRequested();
        var now = SampleExpiryClock(peer);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            caller.ThrowIfCancellationRequested();
            if (!peer.IsActiveAt(now)) throw PeerSession.Unavailable();
            if (_recoveries.Any(entry => entry.Matches(peer) && entry.Local.Registration == local.Offer.RegistrationId))
                throw new SharpLinkException(SharpLinkErrorCode.Aborted, "Previous promotion is still awaiting recovery.");
            if (_recoveries.Count >= Limits.MaxSessions ||
                _recoveries.Sum(entry => (long)entry.Local.Contracts.Count) + item.Local.Contracts.Count > Limits.MaxRoutes ||
                _recoveries.Sum(entry => (long)entry.Remote.Contracts.Count) + item.Remote.Contracts.Count > Limits.MaxRoutes)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Pending promotion capacity exhausted.");
            // Reserve before changing the directory. No concurrent reconnect
            // can observe a local commit without its recovery requirement.
            _recoveries.Add(item);
            try { return UpdateRollout(rollout, local.Offer.Revision, null, true, token, caller); }
            catch
            {
                _recoveries.Remove(item);
                throw;
            }
        }
    }

    internal void ConfirmCoordinated(Guid operation)
    {
        lock (_gate) _recoveries.RemoveAll(item => item.Local.Operation == operation);
    }

    internal PromotionRecovery[] PendingRecovery(PeerSession peer)
    {
        lock (_gate)
            return _recoveries.Count == 0 ? [] : _recoveries.Where(item => item.Matches(peer)).ToArray();
    }

    internal void VerifyInventory(PeerSession peer, PromotionInventory target)
        => VerifyInventory(peer, target, SampleExpiryClock(peer));

    // CheckRecovery already holds _gate and must reuse CheckReady's sample.
    private void VerifyInventory(PeerSession peer, PromotionInventory target, DateTimeOffset? now)
    {
        lock (_gate)
        {
            if (_state != NodeState.Running || !peer.CanReceive || peer.Authentication == null ||
                PublisherEpoch != target.Epoch ||
                !_directory.TryGetValue(target.Contracts[0], out var owner) ||
                owner.RegistrationId != target.Registration || owner.Revision < target.Revision ||
                owner.Primary.Count != target.Contracts.Count || !Visible(owner, peer.EndpointName, peer.Authentication, now))
                throw StalePromotion();
            // A subsequent staging/weight change can advance the revision
            // without replacing this primary. Every generation must still match.
            for (int i = 0; i < target.Contracts.Count; i++)
            {
                var id = target.Contracts[i];
                if (_directory.GetValueOrDefault(id) != owner || !owner.Primary.TryGetValue(id, out var generation) ||
                    generation.Generation != target.Generations[i] ||
                    !generation.Contract.Methods.All(m => owner.Exposure.Permits(m.Name, peer.Authentication)))
                    throw StalePromotion();
            }
        }
    }

    private static SharpLinkException StalePromotion()
        => new(SharpLinkErrorCode.RouteRetired, "Coordinated publication is not current.");

    // Both checks run under _gate. Only publication consumes obligations.
    // A failed Ready write must leave the next handshake responsible for them.
    internal void CheckRecovery(PeerSession peer, PromotionRecovery[] checkedPeers,
        List<PromotionInventory>? checkedLocal, bool publishing, DateTimeOffset? now)
    {
        if (checkedLocal != null)
            foreach (var inventory in checkedLocal) VerifyInventory(peer, inventory, now);
        if (_recoveries.Count != 0)
            foreach (var active in _recoveries)
                if (active.Matches(peer) && !checkedPeers.Contains(active)) throw StalePromotion();
        foreach (var item in checkedPeers) VerifyInventory(peer, item.Local, now);
        if (publishing)
            foreach (var item in checkedPeers) _recoveries.Remove(item);
    }
}

public sealed partial class PeerSession
{
    private PromotionRecovery[] _checkedPeers = [];
    private List<PromotionInventory>? _checkedLocal;
    private int _checkedContracts;

    private void CheckRecovery(bool publishing, DateTimeOffset? now)
    {
        _node.CheckRecovery(this, _checkedPeers, _checkedLocal, publishing, now);
        if (!publishing) return;
        _checkedPeers = [];
        _checkedLocal = null;
    }

    private async Task CheckPeerInventoryAsync(RequiredExchange exchange)
    {
        _checkedPeers = _node.PendingRecovery(this);
        foreach (var item in _checkedPeers)
        {
            if (!_canCoordinate || !CanInvoke) throw Unavailable();
            _node.VerifyInventory(this, item.Local);
            var request = new PeerFrame(PeerOp.Control, _origin, 0, Envelope(13, item.Remote.Encode()));
            if (request.Body.Length > _maxPayload) throw PeerWriter.Capacity();
            var reply = await exchange.RequestAsync(request).ConfigureAwait(false);
            var payload = InventoryPayload(reply, _origin);
            if (!PeerFrame.ReadResult(payload, out _).Span.SequenceEqual(item.Local.Operation.ToByteArray()))
                throw PeerFrame.Protocol();
        }
    }

    private static byte[] InventoryPayload(PeerFrame frame, byte origin)
    {
        if (frame is not { Kind: PeerOp.Control, Id: 0 } || frame.Origin != origin ||
            frame.Body is not [13, 0, _, _, _, _, ..] ||
            BinaryPrimitives.ReadInt32LittleEndian(frame.Body.AsSpan(2)) != frame.Body.Length - 6)
            throw PeerFrame.Protocol();
        return frame.Body[6..];
    }

    private async Task<PeerFrame> ConfirmInventoryAsync(PeerFrame frame, SharpLinkNode.HandshakeAdmission admission,
        CancellationToken token)
    {
        // Only the authenticated endpoint that supports explicit promotion
        // may answer. The handshake never executes or replays a promotion.
        if (_approve == null || Authentication == null || !CanInvoke || !CanReceive) throw PeerFrame.Protocol();
        var item = PromotionInventory.Decode(InventoryPayload(frame, Remote), _node.Limits.MaxRoutes - _checkedContracts);
        _checkedLocal ??= [];
        if (_checkedLocal.Count >= _node.Limits.MaxSessions || _checkedLocal.Any(x => x.Operation == item.Operation))
            throw PeerFrame.Protocol();
        try { _node.VerifyInventory(this, item); }
        catch (SharpLinkException error)
        {
            admission.Reject();
            var rejected = new PeerFrame(PeerOp.Control, Remote, 0, Envelope(13, PeerFrame.Result(error)));
            await RejectHandshakeAsync(rejected, admission, token).ConfigureAwait(false);
            throw;
        }
        _checkedLocal.Add(item);
        _checkedContracts += item.Contracts.Count;
        return new PeerFrame(PeerOp.Control, Remote, 0, Envelope(13, PeerFrame.Result(null, item.Operation.ToByteArray())));
    }
}
