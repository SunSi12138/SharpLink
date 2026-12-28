using System.Collections.Concurrent;

namespace SharpLink.Runtime;

/// <summary>
/// Thread-safe registry of connected symmetric Peer RPC sessions indexed by authenticated
/// <see cref="IPeerSession.PeerId"/>, supporting targeted reverse addressing and per-peer sub-pools
/// without ever leaking traffic across distinct peers (RFC-002 §2.2).
/// </summary>
internal sealed class SharpLinkPeerRegistry : ISharpLinkPeerRegistry
{
    private sealed class PeerBucket
    {
        private readonly Lock _gate = new();
        private IPeerSession[] _sessions = [];
        private uint _roundRobin;
        private bool _retired;

        public int Count => Volatile.Read(ref _sessions).Length;

        public bool TryAdd(IPeerSession session, out bool added)
        {
            lock (_gate)
            {
                if (_retired)
                {
                    added = false;
                    return false;
                }
                if (Array.IndexOf(_sessions, session) >= 0)
                {
                    added = false;
                    return true;
                }
                var next = new IPeerSession[_sessions.Length + 1];
                Array.Copy(_sessions, next, _sessions.Length);
                next[_sessions.Length] = session;
                Volatile.Write(ref _sessions, next);
                added = true;
                return true;
            }
        }

        public bool Remove(IPeerSession session, out bool isEmpty)
        {
            lock (_gate)
            {
                var idx = Array.IndexOf(_sessions, session);
                if (idx < 0)
                {
                    isEmpty = _sessions.Length == 0;
                    return false;
                }

                if (_sessions.Length == 1)
                {
                    Volatile.Write(ref _sessions, []);
                    _retired = true;
                    isEmpty = true;
                    return true;
                }

                var next = new IPeerSession[_sessions.Length - 1];
                if (idx > 0)
                    Array.Copy(_sessions, 0, next, 0, idx);
                if (idx < _sessions.Length - 1)
                    Array.Copy(_sessions, idx + 1, next, idx, _sessions.Length - idx - 1);
                Volatile.Write(ref _sessions, next);
                isEmpty = false;
                return true;
            }
        }

        public bool TrySelect(out IPeerSession? session)
        {
            var snapshot = Volatile.Read(ref _sessions);
            if (snapshot.Length == 0)
            {
                session = null;
                return false;
            }

            if (snapshot.Length == 1)
            {
                session = snapshot[0];
                return true;
            }

            var index = (int)(Interlocked.Increment(ref _roundRobin) % (uint)snapshot.Length);
            session = snapshot[index];
            return true;
        }

        public IReadOnlyList<IPeerSession> Snapshot() => Volatile.Read(ref _sessions);
    }

    private readonly ConcurrentDictionary<string, PeerBucket> _peers = new(StringComparer.Ordinal);
    private int _activeSessions;

    public int ActiveSessionCount => Volatile.Read(ref _activeSessions);
    public int ActivePeerCount => _peers.Count;

    public void Register(IPeerSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.PeerId))
            throw new ArgumentException("Peer session must carry a non-empty PeerId to register.", nameof(session));

        while (true)
        {
            var bucket = _peers.GetOrAdd(session.PeerId, static _ => new PeerBucket());
            if (bucket.TryAdd(session, out var added))
            {
                if (added)
                    Interlocked.Increment(ref _activeSessions);
                return;
            }
            _peers.TryRemove(new KeyValuePair<string, PeerBucket>(session.PeerId, bucket));
        }
    }

    public bool Unregister(IPeerSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.PeerId))
            return false;

        if (!_peers.TryGetValue(session.PeerId, out var bucket))
            return false;

        if (!bucket.Remove(session, out var isEmpty))
            return false;

        Interlocked.Decrement(ref _activeSessions);
        if (isEmpty)
            _peers.TryRemove(new KeyValuePair<string, PeerBucket>(session.PeerId, bucket));
        return true;
    }

    public bool TryGetSession(string peerId, out IPeerSession? session)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
        if (_peers.TryGetValue(peerId, out var bucket))
            return bucket.TrySelect(out session);

        session = null;
        return false;
    }

    public IReadOnlyList<IPeerSession> GetSessions(string peerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
        return _peers.TryGetValue(peerId, out var bucket) ? bucket.Snapshot() : [];
    }
}
