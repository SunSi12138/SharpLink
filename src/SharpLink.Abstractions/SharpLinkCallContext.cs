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
    internal static Scope PushSessionDefault(
        SharpLinkCallContextSnapshot snapshot,
        ExecutionContext parent,
        ref SessionDefaultScope? cache)
    {
        if (!ReferenceEquals(ExecutionContext.Capture(), parent))
            return Push(snapshot);

        var cached = Volatile.Read(ref cache);
        if (cached is not null)
        {
            ExecutionContext.Restore(cached.Installed);
            return new Scope(cached.Previous, cached);
        }

        var previous = SCurrent.Value;
        SCurrent.Value = snapshot;
        // Exact parent match above excludes suppressed flow. SCurrent has no change callback.
        cached = new SessionDefaultScope(parent, ExecutionContext.Capture()!, previous);
        Interlocked.CompareExchange(ref cache, cached, null);
        return new Scope(previous, cached);
    }

    internal sealed record SessionDefaultScope(
        ExecutionContext Parent, ExecutionContext Installed, SharpLinkCallContextSnapshot? Previous);

    internal struct Scope(SharpLinkCallContextSnapshot? previous, SessionDefaultScope? cached = null) : IDisposable
    {
        private int _active = 1;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _active, 0) == 0)
                return;

            // Only restore the entire context when no user code changed it.
            // Otherwise pop our AsyncLocal alone, as an ordinary request does.
            if (cached is not null && ReferenceEquals(ExecutionContext.Capture(), cached.Installed))
                ExecutionContext.Restore(cached.Parent);
            else
                SCurrent.Value = previous;
        }
    }
}
