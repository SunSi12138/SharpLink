namespace SharpLink.Client;

// The pending slot owns terminal notification. Its producer keeps a second
// reference through the real writer/iterator exit, including user DisposeAsync.
// Expose only the token; keep this owner free of connection, codec and application references.
internal sealed class PendingInputProducer : CancellationTokenSource
{
    private int _owners = 1;
    private bool _requestPublished;
    internal bool Started { get; set; }
    // Generated request writers assign one producer to each input direction 1..count.
    internal int PooledSizedCreditInputCount { get; set; }
    // Reading the cached token remains safe when the pending entry loses its last owner.
    internal CancellationToken ProducerToken { get; }
    internal bool RequestPublished => Volatile.Read(ref _requestPublished);

    internal PendingInputProducer() => ProducerToken = base.Token;

    internal void MarkRequestPublished() => Volatile.Write(ref _requestPublished, true);

    internal void Retain() => Interlocked.Increment(ref _owners);

    internal void Release()
    {
        if (Interlocked.Decrement(ref _owners) == 0)
            base.Dispose();
    }

    internal Exception? Terminate(PendingCallCompletionReason reason)
    {
        if (reason == PendingCallCompletionReason.LocalStreamComplete)
        {
            Release();
            return null;
        }
        try { base.Cancel(); return null; }
        catch (Exception exception) { return exception; }
        finally { Release(); }
    }
}

internal sealed partial class PendingRequestTable
{
    private int _activeInputProducerCount;
    internal int ActiveInputProducerCount => Volatile.Read(ref _activeInputProducerCount);

    internal PendingInputProducer? RetainInputProducer(long id)
    {
        ref var slot = ref ReadSlot(id);
        if (Volatile.Read(ref slot) is not { } call)
            return null;
        lock (call.CompletionGate)
        {
            if (call.Id != id || !ReferenceEquals(Volatile.Read(ref slot), call) ||
                call.InputProducer is not { } admission || Volatile.Read(ref _disposed) != 0)
                return null;
            if (Interlocked.Increment(ref _activeInputProducerCount) > _capacity)
            {
                Interlocked.Decrement(ref _activeInputProducerCount);
                throw CreateResourceExhaustedException();
            }
            admission.Retain();
            return admission;
        }
    }

    internal void ReleaseInputProducer(PendingInputProducer admission)
    {
        admission.Release();
        if (Interlocked.Decrement(ref _activeInputProducerCount) == 0)
            _owner.OnPendingCallCapacityIdle();
    }

    internal bool TryStartInputProducer(long id, PendingInputProducer admission, int pooledSizedCreditInputCount = 0)
    {
        ref var slot = ref ReadSlot(id);
        if (Volatile.Read(ref slot) is not { } call)
            return false;
        lock (call.CompletionGate)
        {
            if (call.Id != id || !ReferenceEquals(Volatile.Read(ref slot), call) ||
                !call.RequestPublished || !ReferenceEquals(call.InputProducer, admission) ||
                admission.Started)
                return false;
            if (!call.Deadline.IsExpired(_timeProvider))
            {
                admission.PooledSizedCreditInputCount = pooledSizedCreditInputCount;
                admission.Started = true;
                return true;
            }
        }
        TryComplete(id, PendingCallCompletionReason.DeadlineExceeded);
        return false;
    }
}
