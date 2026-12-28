namespace SharpLink.Runtime;

/// <summary>Physical session addressing is separate from authenticated peer sub-pools.</summary>
internal sealed class SharpLinkPeerRegistry : ISharpLinkPeerRegistry
{
    private sealed class Bucket
    {
        public readonly List<IPeerSession> Sessions = [];
        public uint Next;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Bucket> _peers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IPeerSession> _sessions = new(StringComparer.Ordinal);

    public int ActiveSessionCount => Counts().Sessions;
    public int ActivePeerCount => Counts().Peers;

    private (int Sessions, int Peers) Counts()
    {
        lock (_gate)
        {
            // Dictionary.Remove preserves active enumerators on the supported runtimes.
            foreach (var session in _sessions.Values)
                if (session.State != PeerSessionState.Active)
                    RemoveLocked(session);
            return (_sessions.Count, _peers.Count);
        }
    }

    public void Register(IPeerSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(session.SessionId);
        lock (_gate)
        {
            if (session.State != PeerSessionState.Active)
                throw new InvalidOperationException("Only active peer sessions can be registered.");
            if (_sessions.TryGetValue(session.SessionId, out var existing))
            {
                if (ReferenceEquals(existing, session))
                    return;
                if (existing.State == PeerSessionState.Active)
                    throw new InvalidOperationException("A different active session has this SessionId.");
                RemoveLocked(existing);
            }
            _sessions.Add(session.SessionId, session);
            var key = session.PeerId;
            if (string.IsNullOrWhiteSpace(key))
                return;
            if (!_peers.TryGetValue(key, out var bucket))
                _peers.Add(key, bucket = new Bucket());
            bucket.Sessions.Add(session);
        }
    }

    public bool Unregister(IPeerSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
            return RemoveLocked(session);
    }

    private bool RemoveLocked(IPeerSession session)
    {
        if (!_sessions.TryGetValue(session.SessionId, out var current) || !ReferenceEquals(current, session))
            return false;
        _sessions.Remove(session.SessionId);
        var key = session.PeerId;
        if (!string.IsNullOrWhiteSpace(key) && _peers.TryGetValue(key, out var bucket))
        {
            bucket.Sessions.RemoveAll(existing => ReferenceEquals(existing, session));
            if (bucket.Sessions.Count == 0)
                _peers.Remove(key);
        }
        return true;
    }

    public bool TryGetSessionById(string sessionId, out IPeerSession? session)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out session))
            {
                if (session.State == PeerSessionState.Active)
                    return true;
                RemoveLocked(session);
            }
            session = null;
            return false;
        }
    }

    public bool TryGetSession(string peerId, out IPeerSession? session)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
        lock (_gate)
        {
            if (_peers.TryGetValue(peerId, out var bucket))
            {
                while (bucket.Sessions.Count != 0)
                {
                    var index = (int)(bucket.Next++ % (uint)bucket.Sessions.Count);
                    session = bucket.Sessions[index];
                    if (session.State == PeerSessionState.Active)
                        return true;
                    RemoveLocked(session);
                }
            }
            session = null;
            return false;
        }
    }

    public IReadOnlyList<IPeerSession> GetSessions(string peerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
        lock (_gate)
        {
            if (!_peers.TryGetValue(peerId, out var bucket))
                return [];
            for (var i = bucket.Sessions.Count - 1; i >= 0; i--)
                if (bucket.Sessions[i].State != PeerSessionState.Active)
                    RemoveLocked(bucket.Sessions[i]);
            return bucket.Sessions.ToArray();
        }
    }
}
