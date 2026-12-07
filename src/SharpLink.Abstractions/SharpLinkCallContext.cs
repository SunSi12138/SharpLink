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

    // A real request-log scope can leave other AsyncLocal values in the map.
    // Reinstalling its unchanged parent avoids a second copy of that map.
    internal static DirectUnaryScope PushDirectUnary(
        SharpLinkCallContextSnapshot snapshot, bool restoreRequestLogParent)
    {
        var parent = restoreRequestLogParent ? ExecutionContext.Capture() : null;
        var ordinary = Push(snapshot);
        return new DirectUnaryScope(ordinary, parent, parent is null ? null : ExecutionContext.Capture());
    }

    internal ref struct DirectUnaryScope(Scope ordinary, ExecutionContext? parent, ExecutionContext? installed)
    {
        public void Dispose()
        {
            var original = parent;
            parent = null;
            if (original is not null && ReferenceEquals(ExecutionContext.Capture(), installed))
            {
                ordinary = default;
                ExecutionContext.Restore(original);
            }
            else
            {
                // Keep any unrelated AsyncLocal changes and the caller's flow suppression.
                ordinary.Dispose();
            }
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
