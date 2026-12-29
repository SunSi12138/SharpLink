namespace SharpLink.Server;

public sealed partial class SharpLinkServerBuilder
{
    /// <summary>
    /// Enables Peer RPC and bounds concurrent inbound calls across all connections of each
    /// authenticated subject and tenant on this listener. Anonymous connections count separately.
    /// </summary>
    /// <param name="maxConcurrentCallsPerPeer">Maximum concurrent requests per identity.</param>
    /// <param name="maxActivePeers">Maximum identities with active requests at the same time.</param>
    public SharpLinkServerBuilder UsePeerInboundConcurrency(int maxConcurrentCallsPerPeer, int maxActivePeers = 1024)
    {
        var concurrency = new PeerInboundConcurrency(maxConcurrentCallsPerPeer, maxActivePeers);
        Configure(() => ConfigurePeer().InboundConcurrency = concurrency);
        return this;
    }
}

internal sealed partial class SharpLinkServer
{
    // A dialer hosts one private server per connection. They share only the dialer's
    // inbound budget, without enabling a recursive reverse handshake.
    internal PeerInboundConcurrency? ReverseInboundConcurrency { get; set; }
}

internal sealed partial class ServerConnectionState
{
    // Initialized before publishing Ready. AuthenticationContext can be cleared on
    // disconnect before a handler releases its slot, so snapshot the key once.
    internal PeerInboundConcurrency.Partition? PeerPartition { get; set; }
}

internal sealed class PeerInboundConcurrency
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Partition, int> _calls = [];
    private readonly int _maxCalls;
    private readonly int _maxPeers;

    internal PeerInboundConcurrency(int maxConcurrentCallsPerPeer, int maxActivePeers)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentCallsPerPeer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxActivePeers);
        _maxCalls = maxConcurrentCallsPerPeer;
        _maxPeers = maxActivePeers;
    }

    internal Partition ForConnection(SharpLinkAuthenticationContext? identity, Guid session)
        => string.IsNullOrWhiteSpace(identity?.Subject)
            ? new(this, null, null, session)
            : new(this, identity.Subject, identity.TenantId, default);

    // No connection, claims or metadata may be retained by the shared table.
    internal sealed record Partition(PeerInboundConcurrency Owner, string? Subject, string? Tenant, Guid Session)
    {
        internal ServerCallAdmissionResult TryAcquire()
        {
            lock (Owner._gate)
            {
                if (!Owner._calls.TryGetValue(this, out var count) && Owner._calls.Count >= Owner._maxPeers)
                    return ServerCallAdmissionResult.PeerPartitionCapacityExhausted;
                if (count >= Owner._maxCalls)
                    return ServerCallAdmissionResult.PeerConcurrencyExhausted;
                Owner._calls[this] = count + 1;
                return ServerCallAdmissionResult.Acquired;
            }
        }

        internal void Release()
        {
            lock (Owner._gate)
            {
                var remaining = Owner._calls[this] - 1;
                if (remaining == 0)
                    Owner._calls.Remove(this);
                else
                    Owner._calls[this] = remaining;
            }
        }
    }
}
