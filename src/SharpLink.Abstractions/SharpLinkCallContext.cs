namespace SharpLink.Abstractions;

/// <summary>Provides access to metadata for the currently executing server RPC.</summary>
public static class SharpLinkCallContext
{
    private static readonly AsyncLocal<SharpLinkCallContextSnapshot?> SCurrent = new();

    /// <summary>Gets the current call snapshot, or <see langword="null"/> when the method does not request a context or outside server dispatch.</summary>
    public static SharpLinkCallContextSnapshot? Current => SCurrent.Value;

    internal static Scope Push(SharpLinkCallContextSnapshot? snapshot)
    {
        var previous = SCurrent.Value;
        SCurrent.Value = snapshot;
        return new Scope(previous);
    }

    // Only the connection's already-live parent context may seed this cache.
    // A request with an additional ambient scope takes the ordinary Push.
    internal static DirectUnaryScope PushSessionDefault(
        SharpLinkCallContextSnapshot snapshot,
        ExecutionContext parent,
        ref SessionDefaultScope? cache)
    {
        if (!ReferenceEquals(ExecutionContext.Capture(), parent))
            return new DirectUnaryScope(Push(snapshot));

        var cached = Volatile.Read(ref cache);
        if (cached is not null)
        {
            ExecutionContext.Restore(cached.Installed);
            return new DirectUnaryScope(cached);
        }

        var previous = SCurrent.Value;
        SCurrent.Value = snapshot;
        // Exact parent match above excludes suppressed flow. SCurrent has no change callback.
        cached = new SessionDefaultScope(parent, ExecutionContext.Capture()!, previous);
        Interlocked.CompareExchange(ref cache, cached, null);
        return new DirectUnaryScope(cached);
    }

    internal sealed class SessionDefaultScope(
        ExecutionContext parent, ExecutionContext installed, SharpLinkCallContextSnapshot? previous)
    {
        internal ExecutionContext Installed { get; } = installed;

        internal void Restore()
        {
            // Only restore the entire context when no user code changed it.
            // Otherwise pop our AsyncLocal alone, as an ordinary request does.
            if (ReferenceEquals(ExecutionContext.Capture(), Installed))
                ExecutionContext.Restore(parent);
            else
                SCurrent.Value = previous;
        }
    }

    // Only direct two-way Unary dispatch uses this token. External and
    // streaming call scopes keep their original type and restoration path.
    internal ref struct DirectUnaryScope
    {
        private Scope _ordinary;
        private SessionDefaultScope? _cached;

        internal DirectUnaryScope(Scope ordinary) => _ordinary = ordinary;
        internal DirectUnaryScope(SessionDefaultScope cached) => _cached = cached;

        public void Dispose()
        {
            if (_cached is not { } cached)
            {
                _ordinary.Dispose();
                return;
            }

            _cached = null;
            cached.Restore();
        }
    }

    internal struct Scope(SharpLinkCallContextSnapshot? previous) : IDisposable
    {
        private int _active = 1;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _active, 0) == 0)
                return;

            SCurrent.Value = previous;
        }
    }
}
