namespace SharpLink.Runtime;

// Shared only by an inbound service host and its associated outbound client. The
// listener gives each peer a separate client. A dialer can own a connection pool.
// Both directions at this endpoint use the same monotonic TimeProvider.
internal sealed class PeerDeadlinePropagation
{
    private readonly AsyncLocal<Scope?> _current = new();

    internal RpcDeadline Current => _current.Value is { Active: true } scope ? scope.Deadline : default;

    internal Scope Enter(RpcDeadline deadline)
    {
        var scope = new Scope(_current, _current.Value, deadline);
        _current.Value = scope;
        return scope;
    }

    internal sealed class Scope(AsyncLocal<Scope?> current, Scope? previous, RpcDeadline deadline) : IDisposable
    {
        internal RpcDeadline Deadline { get; } = deadline;
        internal volatile bool Active = true;

        public void Dispose()
        {
            // A detached task can still hold a copy of the ExecutionContext. Invalidate
            // that copy too, without retaining the session, user data or clock here.
            Active = false;
            current.Value = previous;
        }
    }
}
