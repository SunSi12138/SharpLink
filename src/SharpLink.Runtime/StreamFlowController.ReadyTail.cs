namespace SharpLink.Runtime;

internal sealed partial class StreamFlowController
{
    // This lookup is only an allocation shortcut. Keep its worst-case lock work
    // bounded when a later connection-blocked predecessor requires the ordinary pass.
    private const int MaxReadyTailProbe = 8;

    // Under the flow gate, AdmitWaiters skips exactly these predecessors without
    // changing their state or any credit. A ready tail would complete inside this
    // same lock; do not construct a receipt only to return it already completed.
    private bool AllPredecessorsBlockedOnOtherStreams(StreamKey tail)
    {
        Debug.Assert(_gate.IsHeldByCurrentThread);
        if (_waiters.Count > MaxReadyTailProbe ||
            (_waiters.Last is { } last && !HasConnectionCredit(_sendConnectionCredit, last.EncodedBytes)))
            return false;
        for (var older = _waiters.First; older is not null; older = older.Next)
        {
            if (older.CanCreateState || older.Key == tail ||
                !HasConnectionCredit(_sendConnectionCredit, older.EncodedBytes) ||
                !_sendStates.TryGetValue(older.Key, out var state) ||
                state.Completed || state.AbortException is not null ||
                HasStreamCredit(state.Credit, older.EncodedBytes))
                return false;
        }
        return true;
    }
}
