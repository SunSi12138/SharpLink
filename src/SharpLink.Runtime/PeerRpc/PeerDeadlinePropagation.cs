namespace SharpLink.Runtime;

// Each endpoint owns a monotonic clock and a separate ambient slot. An outbound
// client on the listener may belong to another connection of the same identity.
internal sealed class PeerDeadlinePropagation
{
    private readonly AsyncLocal<Scope?> _current;
    private readonly string? _subject;
    private readonly string? _tenant;

    internal PeerDeadlinePropagation() => _current = new();

    private PeerDeadlinePropagation(AsyncLocal<Scope?> current, string subject, string? tenant)
        => (_current, _subject, _tenant) = (current, subject, tenant);

    internal PeerDeadlinePropagation ForPeer(SharpLinkAuthenticationContext? identity)
        => string.IsNullOrWhiteSpace(identity?.Subject)
            ? new()
            : new(_current, identity.Subject, identity.TenantId);

    internal RpcDeadline Current
        => _current.Value is { Owner: { } owner } scope &&
           _subject == owner._subject && _tenant == owner._tenant ? scope.Deadline : default;

    internal Scope Enter(RpcDeadline deadline)
    {
        var scope = new Scope(this, _current.Value, deadline);
        _current.Value = scope;
        return scope;
    }

    internal sealed class Scope(PeerDeadlinePropagation owner, Scope? previous, RpcDeadline deadline) : IDisposable
    {
        internal RpcDeadline Deadline { get; } = deadline;
        private PeerDeadlinePropagation? _owner = owner;
        internal PeerDeadlinePropagation? Owner => Volatile.Read(ref _owner);

        public void Dispose()
        {
            // Detached execution contexts can outlive a call. Invalidate all copies
            // and drop the identity without retaining the session or credentials.
            var active = Interlocked.Exchange(ref _owner, null);
            if (active is not null)
                active._current.Value = previous;
        }
    }
}
