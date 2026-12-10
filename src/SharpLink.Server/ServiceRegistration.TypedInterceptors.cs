namespace SharpLink.Server;

internal sealed partial class ServiceRegistration
{
    private FrozenDictionary<long, RpcGeneratedMethodExecutor>? _typedExecutors;

    internal RpcGeneratedMethodExecutor CaptureTypedExecutor(in NStudyMethodFacts facts)
    {
        var typed = Volatile.Read(ref _typedExecutors);
        return typed is not null && typed.TryGetValue(facts.Descriptor.MethodId, out var execute)
            ? execute
            : GetNStudyExecutor(facts.ExecutorSlot);
    }

    // Publication callers hold the Server registry lock. The running body only
    // keeps the captured delegate; clearing this table cannot change that call.
    internal void SetTypedExecutor(long method, RpcGeneratedMethodExecutor? execute)
    {
        if (execute is null && _typedExecutors is null)
            return;

        var next = _typedExecutors is { } current
            ? new Dictionary<long, RpcGeneratedMethodExecutor>(current)
            : new();
        if (execute is null)
            next.Remove(method);
        else
            next[method] = execute;
        Volatile.Write(ref _typedExecutors, next.Count == 0 ? null : next.ToFrozenDictionary());
    }

    internal void RequireReplacementTypedExecutors(ServiceRegistration old, RpcGeneratedMethodExecutor reject)
    {
        if (Volatile.Read(ref old._typedExecutors) is not { } previous)
            return;

        Dictionary<long, RpcGeneratedMethodExecutor>? required = null;
        foreach (var method in previous.Keys)
            if (_nStudyMethods.ContainsKey(method))
                (required ??= new())[method] = reject;

        // Only method IDs and the neutral rejecting executor cross generations.
        Volatile.Write(ref _typedExecutors, required?.ToFrozenDictionary());
    }

    private void ClearTypedExecutors() => Volatile.Write(ref _typedExecutors, null);
}
