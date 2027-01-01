namespace SharpLink.Runtime;

internal sealed partial class SharedMemoryPipeWriter
{
    // The session pump has already awaited its previous flush. Only its
    // synchronous copy has a guaranteed finally; an external PipeWriter
    // caller can abandon a reservation without ever calling Advance.
    private const int Idle = 0, Copying = 1, Abort = 2, Publish = 3;
    private int _pumpState;

    internal void EnterPumpCopy()
    {
        if (Interlocked.CompareExchange(ref _pumpState, Copying, Idle) != Idle)
        {
            ObjectDisposedException.ThrowIf(IsCompleted, this);
            throw new InvalidOperationException("A shared-memory write is already in progress.");
        }
    }

    internal void ExitPumpCopy()
    {
        // Close and copy exit elect exactly one finalizer. A concurrent
        // close leaves its decision here and joins through _completion.
        var state = Interlocked.CompareExchange(ref _pumpState, Idle, Copying);
        if (state != Copying)
            _ = FinishCompletionAsync(_completion!, state == Publish);
    }

    public override void Complete(Exception? exception = null)
    {
        // Signal immediately. Only the asynchronous completion and disposal
        // paths can join a copy or flush whose own listener called Complete.
        var completion = CompleteWriterAsync(publishDirect: false);
        if (completion.IsCompleted)
            completion.GetAwaiter().GetResult();
    }

    public override ValueTask CompleteAsync(Exception? exception = null)
        => CompleteWriterAsync(publishDirect: exception is null);

    internal ValueTask CompleteWriterAsync(bool publishDirect)
    {
        // A synchronous meter callback may start completion inside FlushAsync
        // or reenter from the final data signal. Publish the join before either
        // waking a blocked flush or invoking another observer.
        if (Volatile.Read(ref _completion) is { } existing)
            return new ValueTask(existing.Task);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _completion, completion, null) is { } other)
            return new ValueTask(other.Task);

        if (Interlocked.Exchange(ref _pumpState, publishDirect ? Publish : Abort) == Idle)
            _ = FinishCompletionAsync(completion, publishDirect);
        return new ValueTask(completion.Task);
    }

    private async Task FinishCompletionAsync(TaskCompletionSource completion, bool publishDirect)
    {
        try
        {
            _control.PulseSpaceWaiter();
            // Even a direct-only flush reads the ring after publishing data.
            // Never block its stack or let connection disposal unmap it early.
            await _flushGate.WaitAsync().ConfigureAwait(false);
            try
            {
                // Graceful completion publishes already reserved ring bytes.
                // Transport disposal aborts them. Neither path waits for peer space.
                if (publishDirect && _lastBufferKind == BufferKind.None)
                    PublishDirectWrites();
                _direction.CloseWriter();
                if (_direction.TakeReaderWaiting() | TakePeerReaderArmed())
                    _control.SignalDataAvailable();
                _spillBuffer = null;
                if (_spill is not null)
                    CleanupSpill();
            }
            finally
            {
                _flushGate.Release();
            }
            completion.SetResult();
        }
        catch (Exception exception)
        {
            completion.SetException(exception);
        }
    }

    private void CleanupSpill()
    {
        _spill?.Dispose();
        _spill = null;
        _lastBufferKind = BufferKind.None;
        _lastMemoryLength = 0;
    }
}
