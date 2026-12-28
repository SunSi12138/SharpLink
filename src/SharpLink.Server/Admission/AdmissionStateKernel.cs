namespace SharpLink.Server;

/// <summary>
/// Stable server-scoped owner for mutable admission accounting and limiter state. Programs are
/// immutable publications that hold references into this kernel; ordinary program retirement does
/// not cancel queued or active work.
/// </summary>
internal sealed partial class AdmissionStateKernel : IAsyncDisposable
{
    private readonly Lock _accountingGate = new();
    private readonly Lock _registryGate = new();
    private readonly Dictionary<AdmissionRuleStateKey, List<ConcurrencyStateEntry>> _concurrencyStates = [];
    private readonly Dictionary<AdmissionRuleStateKey, ResizableConcurrencyState> _publishedConcurrencyStates = [];
    private readonly Dictionary<AdmissionRateStateKey, RateStateEntry> _rateStates = [];
    private readonly Dictionary<AdmissionRuleStateKey, AdmissionRateState> _publishedRateStates = [];
    private readonly Dictionary<AdmissionPartitionStateKey, PartitionStateEntry> _partitionStates = [];
    private readonly HashSet<AdmissionProgram> _programs = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<AdmissionProgram> _retiredPrograms = new(ReferenceEqualityComparer.Instance);
    private readonly CancellationTokenSource _draining = new();
    private readonly TimeProvider _timeProvider;
    private TaskCompletionSource<bool>? _queueDrainWaiter;
    private TaskCompletionSource<bool>? _permitsDrainWaiter;
    private TaskCompletionSource<bool> _programsDrained = CompletedSignal();
    private int _queuedCalls;
    private int _queuedInputOwners;
    private long _queuedBytes;
    private int _activePermits;
    private long _concurrencyTargetVersion;
    private long _nextRateStateGeneration;
    private long _nextPartitionStateGeneration;
    private bool _hasPublishedConcurrencyLineage;
    private bool _hasPublishedRateLineage;
    private bool _hasPublishedPartitionLineage;
    private AdmissionPartitionStateBinding? _publishedPartitionState;
    private int _disposed;

    internal AdmissionStateKernel(TimeProvider timeProvider)
        => _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    internal TimeProvider TimeProvider => _timeProvider;

    internal CancellationToken DrainingToken => _draining.Token;

    internal bool IsDraining => _draining.IsCancellationRequested || Volatile.Read(ref _disposed) != 0;

    internal Action? BeforeReclaimedStateDisposalForTests { get; set; }

    internal Action<int, int>? AfterConcurrencyResizeForTests { get; set; }

    internal Action? ConcurrencyTargetTransitionObservedForTests { get; set; }

    internal int QueuedCalls => Volatile.Read(ref _queuedCalls);

    internal long QueuedBytes => Volatile.Read(ref _queuedBytes);

    internal int ActivePermits => Volatile.Read(ref _activePermits);

    internal long ReadStableConcurrencyTargetVersion()
    {
        var spinner = new SpinWait();
        while (true)
        {
            var version = Volatile.Read(ref _concurrencyTargetVersion);
            if ((version & 1L) == 0)
                return version;
            ConcurrencyTargetTransitionObservedForTests?.Invoke();
            spinner.SpinOnce();
        }
    }

    internal bool IsConcurrencyTargetVersionCurrent(long version)
        => Volatile.Read(ref _concurrencyTargetVersion) == version;

    internal void BeginConcurrencyTargetCommit()
    {
        var version = Interlocked.Increment(ref _concurrencyTargetVersion);
        if ((version & 1L) == 0)
            throw new InvalidOperationException("Admission concurrency target commit was already open.");
    }

    internal void CompleteConcurrencyTargetCommit()
    {
        var version = Interlocked.Increment(ref _concurrencyTargetVersion);
        if ((version & 1L) != 0)
            throw new InvalidOperationException("Admission concurrency target commit was not open.");
    }

    internal int RetiredProgramCount
    {
        get
        {
            lock (_registryGate)
                return _retiredPrograms.Count;
        }
    }

    internal int LiveProgramCount
    {
        get
        {
            lock (_registryGate)
                return _programs.Count;
        }
    }

    internal void RegisterProgram(AdmissionProgram program)
    {
        lock (_registryGate)
        {
            ThrowIfProgramBuildClosed();
            if (!_programs.Add(program))
                throw new InvalidOperationException("Admission program was registered twice.");
            if (_programs.Count == 1)
            {
                _programsDrained = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    internal void OnProgramRetired(AdmissionProgram program)
    {
        lock (_registryGate)
        {
            if (_programs.Contains(program))
                _retiredPrograms.Add(program);
        }
    }

    internal void TryReclaimProgram(AdmissionProgram program)
    {
        if (!program.TryBeginReclaim())
            return;

        List<IDisposable>? dispose = null;
        TaskCompletionSource<bool>? programsDrained = null;
        lock (_registryGate)
        {
            if (!_programs.Remove(program))
                throw new InvalidOperationException("Admission program reclamation lost its registered program.");
            _retiredPrograms.Remove(program);
            ReleaseBindingsLocked(program.Controller, ref dispose);
            if (_programs.Count == 0)
                programsDrained = _programsDrained;
        }

        if (dispose is { Count: > 0 })
            BeforeReclaimedStateDisposalForTests?.Invoke();
        DisposeStates(dispose);
        program.Controller.DetachReclaimedState(program);
        program.CompleteReclaim();
        programsDrained?.TrySetResult(true);
    }

    internal bool TryReserveQueue(
        int retainedBytes,
        int maxQueuedCalls,
        long maxQueuedBytes,
        out string reason)
    {
        lock (_accountingGate)
        {
            if (IsDraining)
            {
                reason = "draining";
                return false;
            }
            if (_queuedCalls >= maxQueuedCalls)
            {
                reason = "queue_count";
                return false;
            }
            if (retainedBytes > maxQueuedBytes - _queuedBytes)
            {
                reason = "queue_bytes";
                return false;
            }
            _queuedCalls++;
            _queuedBytes += retainedBytes;
        }
        SharpLinkTelemetry.AddAdmissionQueuedCalls(1);
        reason = string.Empty;
        return true;
    }

    internal Func<bool, Task>? QueueReleaseForTests { get; set; }
    internal Action? QueueDrainPendingForTests { get; set; }

    internal void ReleaseQueue(int retainedBytes)
    {
        TaskCompletionSource<bool>? drained = null;
        lock (_accountingGate)
        {
            if (--_queuedCalls < 0)
                throw new InvalidOperationException("Admission queued call accounting underflowed.");
            _queuedBytes -= retainedBytes;
            if (_queuedBytes < 0)
                throw new InvalidOperationException("Admission queued byte accounting underflowed.");
            drained = TakeQueueDrainWaiterLocked();
        }
        drained?.TrySetResult(true);
        SharpLinkTelemetry.AddAdmissionQueuedCalls(-1);
    }

    // A decision can release queue accounting before rejected inputs are cleaned up.
    // Only queued stream requests hold this second ownership, never active handlers.
    internal void BeginQueuedInput()
    {
        lock (_accountingGate)
            _queuedInputOwners++;
    }

    internal void EndQueuedInput()
    {
        TaskCompletionSource<bool>? drained;
        lock (_accountingGate)
        {
            if (--_queuedInputOwners < 0)
                throw new InvalidOperationException("Queued input ownership underflowed.");
            drained = TakeQueueDrainWaiterLocked();
        }
        drained?.TrySetResult(true);
    }

    private TaskCompletionSource<bool>? TakeQueueDrainWaiterLocked()
    {
        if (_queuedCalls != 0 || _queuedInputOwners != 0)
            return null;
        var waiter = _queueDrainWaiter;
        _queueDrainWaiter = null;
        return waiter;
    }

    private Task QueueDrainLocked()
        => _queuedCalls == 0 && _queuedInputOwners == 0
            ? Task.CompletedTask
            : (_queueDrainWaiter ??= new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    internal Task WaitForQueueCleanupAsync()
    {
        Task drain;
        lock (_accountingGate)
            drain = QueueDrainLocked();
        if (!drain.IsCompleted)
            QueueDrainPendingForTests?.Invoke();
        return drain;
    }

    internal void OnLeaseCreated()
    {
        lock (_accountingGate)
            _activePermits++;
        SharpLinkTelemetry.AddAdmissionActivePermits(1);
    }

    internal void OnLeaseDisposed()
    {
        TaskCompletionSource<bool>? drained = null;
        lock (_accountingGate)
        {
            if (--_activePermits < 0)
                throw new InvalidOperationException("Admission active permit accounting underflowed.");
            if (_activePermits == 0)
            {
                drained = _permitsDrainWaiter;
                _permitsDrainWaiter = null;
            }
        }
        drained?.TrySetResult(true);
        SharpLinkTelemetry.AddAdmissionActivePermits(-1);
    }

    internal void StopAccepting()
    {
        try
        {
            _draining.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        AdmissionProgram[] programs;
        lock (_registryGate)
            programs = [.. _programs];
        foreach (var program in programs)
            program.Retire();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        StopAccepting();
        while (true)
        {
            Task queueDrained;
            Task permitsDrained;
            Task programsDrained;
            lock (_accountingGate)
            {
                queueDrained = QueueDrainLocked();
                permitsDrained = _activePermits == 0
                    ? Task.CompletedTask
                    : (_permitsDrainWaiter ??= new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            lock (_registryGate)
                programsDrained = _programsDrained.Task;

            await Task.WhenAll(queueDrained, permitsDrained, programsDrained).ConfigureAwait(false);

            lock (_accountingGate)
            {
                if (_queuedCalls != 0 || _queuedInputOwners != 0 || _activePermits != 0)
                    continue;
            }
            lock (_registryGate)
            {
                if (_programs.Count == 0)
                    break;
            }
        }

        List<IDisposable> dispose = [];
        lock (_registryGate)
        {
            foreach (var entries in _concurrencyStates.Values)
                foreach (var entry in entries)
                    dispose.Add(entry.State);
            foreach (var entry in _rateStates.Values)
                dispose.Add(entry.State);
            foreach (var entry in _partitionStates.Values)
                dispose.Add(entry.Pool);
            _concurrencyStates.Clear();
            _publishedConcurrencyStates.Clear();
            _hasPublishedConcurrencyLineage = false;
            _rateStates.Clear();
            _publishedRateStates.Clear();
            _hasPublishedRateLineage = false;
            _partitionStates.Clear();
            _publishedPartitionState = null;
            _hasPublishedPartitionLineage = false;
            _retiredPrograms.Clear();
        }
        DisposeStates(dispose);
        if (Interlocked.Exchange(ref _queueCancellations, null) is { } queueCancellations)
        {
            for (var i = 0; i < queueCancellations.Length; i++)
                Interlocked.Exchange(ref queueCancellations[i], null)?.Dispose();
        }
        _draining.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(AdmissionStateKernel));
    }

    private static void DisposeStates(List<IDisposable>? states)
    {
        if (states is null)
            return;
        foreach (var state in states)
            state.Dispose();
    }

    private static TaskCompletionSource<bool> CompletedSignal()
    {
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult(true);
        return signal;
    }
}
