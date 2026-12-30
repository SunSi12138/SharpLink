using SharpLink.Runtime;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    private readonly SharpLinkPeerRegistry _peers;
    private readonly Dictionary<Type, PeerContract> _peerContracts = [];
    private readonly HashSet<Session> _publishedPeers = [];

    /// <summary>Gets the registry used to locate connected peers by session ID or authenticated subject.</summary>
    public ISharpLinkPeerRegistry Peers => _peers;

    /// <summary>Allows a generated contract to be called on authenticated WebSocket and stdio peers.</summary>
    /// <param name="authorize">Checks the verified identity when connecting and on each outbound call.</param>
    /// <param name="name">Optional wire name in place of the schema's short contract name.</param>
    /// <remarks>This registration does not expose a local service or publish its schema.</remarks>
    public void RegisterPeerContract<TContract>(Func<SharpLinkAuthenticationContext, bool> authorize,
        string? name = null) where TContract : IService
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(authorize);
        var (schema, _, contract, _) = ResolveContract<TContract>();
        name ??= schema.ContractName;
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('.') || name.StartsWith("$/", StringComparison.Ordinal) ||
            _peerContracts.Values.Any(existing => existing.Name == name))
            throw new ArgumentException("Reserved or duplicate peer contract name.", nameof(name));
        _runtime ??= new SharpLinkRuntimeContextBuilder().Build();
        var provider = RpcGeneratedCodecResolver.GetProvider(_runtime, typeof(TContract).Assembly);
        _peerContracts.Add(typeof(TContract), new PeerContract(schema, name, authorize,
            channel => contract.ProxyFactory(channel, provider)));
    }

    private sealed record PeerContract(SharpLinkContractSchema Schema, string Name,
        Func<SharpLinkAuthenticationContext, bool> Authorize, Func<IRpcContractChannel, object> CreateProxy)
    {
        internal bool Allows(SharpLinkAuthenticationContext identity)
        {
            try { return Authorize(identity); }
            catch (Exception) { return false; }
        }
    }

    private async Task StopPeersAsync()
    {
        Session[] sessions;
        lock (_publishedPeers) sessions = _publishedPeers.ToArray();
        foreach (var session in sessions)
            await session.StopAsync().ConfigureAwait(false);
        foreach (var session in sessions)
            await session.Finished.ConfigureAwait(false);
    }

    internal sealed partial class Session
    {
        private readonly Lock _peerGate = new();
        private readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Peer? _peer;
        private Dictionary<Type, PeerContract>? _allowed;
        private volatile bool _draining;
        private int _operations;
        private Task? _drain;
        internal Task Finished => _finished.Task;

        private static SharpLinkException PeerUnavailable()
            => new(SharpLinkErrorCode.Unavailable, "The peer is no longer accepting calls.");

        private void Publish()
        {
            var authentication = Authentication;
            if (Owner._peerContracts.Count == 0 || authentication is null ||
                string.IsNullOrWhiteSpace(authentication.Subject)) return;

            _allowed = Owner._peerContracts.Where(pair => pair.Value.Allows(authentication))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            if (_allowed.Count == 0 || authentication.IsExpired()) return;
            lock (Owner._publishedPeers)
            {
                ObjectDisposedException.ThrowIf(Owner._disposed != 0, Owner);
                _incoming = new(StringComparer.Ordinal);
                _peer = new Peer(this, ConnectionId, authentication.Subject);
                Owner._publishedPeers.Add(this);
                Owner._peers.Register(_peer);
            }
        }

        private void BeginDrain()
        {
            lock (_peerGate)
            {
                _draining = true;
                if (_operations == 0) _idle.TrySetResult();
            }
            if (_peer is not null) Owner._peers.Unregister(_peer);
        }

        private bool TryEnter(bool continuingStream = false)
        {
            lock (_peerGate)
            {
                if (_closed.IsCancellationRequested || _inputEnded.IsCancellationRequested) return false;
                if (_draining && (!continuingStream || _idle.Task.IsCompleted)) return false;
                ++_operations;
                return true;
            }
        }

        private void Leave()
        {
            lock (_peerGate)
                if (--_operations == 0 && _draining) _idle.TrySetResult();
        }

        private async Task FinishAsync()
        {
            if (_peer is null) return;
            await _idle.Task.ConfigureAwait(false);
            // No new close can start after this point. Join any committed close before
            // disposing the writer, including when no caller remains to observe it.
            Task drain;
            lock (_peerGate) drain = _drain ??= Task.CompletedTask;
            await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _peer.Detach();
            lock (Owner._publishedPeers) Owner._publishedPeers.Remove(this);
            _finished.TrySetResult();
        }

        internal async ValueTask StopAsync()
        {
            BeginDrain();
            try
            {
                if (_lifetime is { } lifetime) await lifetime.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { }
        }

        private Task DrainAsync()
        {
            BeginDrain();
            lock (_peerGate) return _drain ??= DrainCoreAsync();
        }

        private async Task DrainCoreAsync()
        {
            await _idle.Task.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (CloseOutput is not { } closeOutput)
            {
                await StopAsync().ConfigureAwait(false);
                return;
            }
            try
            {
                await _sendGate.WaitAsync(_closed).ConfigureAwait(false);
                try
                {
                    _lifetime?.CancelAfter(Options.RequestTimeout);
                    await closeOutput(_closed).ConfigureAwait(false);
                }
                finally { _sendGate.Release(); }
            }
            catch (Exception)
            {
                await StopAsync().ConfigureAwait(false);
                throw;
            }
        }

        private void RequirePermission(PeerContract contract)
        {
            if (!contract.Allows(Authentication!))
                throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Peer access denied.");
            if (Authentication!.IsExpired())
                throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");
        }

        private sealed class Peer(Session target, string sessionId, string peerId) : IPeerSession
        {
            private Session? _target = target;
            public string SessionId => sessionId;
            public string PeerId => peerId;
            public PeerTransportRole TransportRole => PeerTransportRole.Listener;
            public bool IsBidirectionalEnabled => true;
            public PeerSessionState State => Volatile.Read(ref _target) switch
            {
                null => PeerSessionState.Closed,
                var active when active._draining || active.Authentication!.IsExpired() => PeerSessionState.Draining,
                _ => PeerSessionState.Active
            };

            internal void Detach() => Interlocked.Exchange(ref _target, null);

            internal Session RequireActive()
            {
                var session = Volatile.Read(ref _target);
                if (session is null || session._draining || session._closed.IsCancellationRequested)
                    throw PeerUnavailable();
                return session;
            }

            public TContract GetProxy<TContract>() where TContract : IService
            {
                var session = RequireActive();
                if (!session._allowed!.TryGetValue(typeof(TContract), out var contract))
                    throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Peer contract unavailable.");
                session.RequirePermission(contract);
                return (TContract)contract.CreateProxy(new PeerChannel(this, contract, session.Runtime,
                    session.Options.RequestTimeout));
            }

            public async ValueTask InitiateGoAwayAsync(SharpLinkErrorCode reason = SharpLinkErrorCode.Unavailable,
                string? message = null, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reason == SharpLinkErrorCode.Unknown || !Enum.IsDefined(reason))
                    throw new ArgumentOutOfRangeException(nameof(reason));
                if (Volatile.Read(ref _target) is not { } session) return;
                var drain = session.DrainAsync();
                // A handler owns a slot through its final reply. Waiting on that slot
                // here would deadlock. External waiters still join the same drain.
                if (!JsonRpcPeer.IsHandling(this))
                    await drain.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            public ValueTask DisposeAsync() => Volatile.Read(ref _target)?.StopAsync() ?? default;
        }

        private IRpcRuntimeContext Runtime => Owner._runtime!;
    }
}
