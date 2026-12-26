using System.Runtime.ExceptionServices;
using System.Linq;

namespace SharpLink.Runtime;

internal enum TaskObservationMode : byte
{
    FrameworkOwned,
    ExternallyObserved
}

internal sealed class FrameworkTaskRegistration
{
    private readonly Action _onCompleted;
    internal FrameworkTaskRegistration? NextPooled;

    internal FrameworkTaskRegistration(FrameworkTaskSupervisor supervisor)
    {
        Supervisor = supervisor;
        _onCompleted = OnTaskCompleted;
    }

    internal FrameworkTaskSupervisor Supervisor { get; }

    internal Task? Task { get; private set; }

    internal string Operation { get; private set; } = null!;

    internal TaskObservationMode ObservationMode { get; private set; }

    internal Func<Exception, bool> ShutdownExpectedExceptionClassifier { get; private set; } = null!;

    internal long Sequence { get; private set; }

    internal Action OnCompleted => _onCompleted;

    internal void Initialize(
        Task? task,
        string operation,
        TaskObservationMode observationMode,
        Func<Exception, bool> shutdownExpectedExceptionClassifier,
        long sequence)
    {
        Task = task;
        Operation = operation;
        ObservationMode = observationMode;
        ShutdownExpectedExceptionClassifier = shutdownExpectedExceptionClassifier;
        Sequence = sequence;
    }

    internal void Clear()
    {
        Task = null;
        Operation = null!;
        ObservationMode = default;
        ShutdownExpectedExceptionClassifier = null!;
        Sequence = 0;
    }

    private void OnTaskCompleted()
        => Supervisor.Complete(this, Task!);
}

internal sealed record FrameworkTaskDiagnosticSnapshot(
    string Operation,
    TaskObservationMode ObservationMode,
    TaskStatus Status);

internal sealed record FrameworkTaskSupervisorSnapshot(
    bool IsSealed,
    bool IsDrained,
    long TotalTracked,
    int ActiveTasks,
    int FrameworkOwnedTasks,
    int ExternallyObservedTasks,
    int RetainedFailures,
    int DroppedFailures,
    int SuppressedShutdownFailures,
    int LateRegistrations,
    int RejectedRegistrations,
    int TruncatedOperations,
    IReadOnlyList<FrameworkTaskDiagnosticSnapshot> Operations);

internal sealed class FrameworkTaskSupervisor
{
    private const int MaximumRetainedFailures = 64;
    private const int MaximumSnapshotOperations = 32;
    private const int MaximumRetainedRegistrations = 16;

    private readonly Lock _gate = new();
    private readonly Dictionary<object, FrameworkTaskRegistration> _active =
        new(ReferenceEqualityComparer.Instance);
    private readonly List<ExceptionDispatchInfo> _failures = [];
    private readonly Action<string, Exception>? _unexpectedFaultObserver;
    private FrameworkTaskRegistration? _registrationPool;
    private int _registrationPoolCount;
    private TaskCompletionSource<bool>? _drainSignal;
    private long _nextSequence;
    private long _totalTracked;
    private int _droppedFailures;
    private int _pendingDroppedFailures;
    private int _suppressedShutdownFailures;
    private int _lateRegistrations;
    private int _rejectedRegistrations;
    private bool _sealed;
    private bool _drainStarted;

    internal FrameworkTaskSupervisor(Action<string, Exception>? unexpectedFaultObserver = null)
        => _unexpectedFaultObserver = unexpectedFaultObserver;

    internal void Track(
        Task task,
        string operation,
        TaskObservationMode observationMode,
        Func<Exception, bool> shutdownExpectedExceptionClassifier)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(shutdownExpectedExceptionClassifier);
        if (!Enum.IsDefined(observationMode))
            throw new ArgumentOutOfRangeException(nameof(observationMode));

        FrameworkTaskRegistration registration;
        lock (_gate)
        {
            if (_drainStarted && _active.Count == 0)
            {
                _rejectedRegistrations++;
                ObserveRejectedTask(task);
                throw new InvalidOperationException(
                    $"Framework task '{operation}' cannot be registered after supervisor drain has completed.");
            }
            if (task.IsCompletedSuccessfully)
            {
                // Async methods that complete synchronously can share Task.CompletedTask. Such
                // invocations are already terminal and have no fault to observe, so Task object
                // identity cannot be used to reject another logical registration.
                ++_nextSequence;
                _totalTracked++;
                if (_sealed)
                    _lateRegistrations++;
                return;
            }
            if (_active.ContainsKey(task))
            {
                throw new InvalidOperationException(
                    $"Framework task '{operation}' is already registered with this supervisor.");
            }

            if (_registrationPool is { } pooled)
            {
                _registrationPool = pooled.NextPooled;
                pooled.NextPooled = null;
                _registrationPoolCount--;
                registration = pooled;
            }
            else
            {
                registration = new FrameworkTaskRegistration(this);
            }
            registration.Initialize(
                task,
                operation,
                observationMode,
                shutdownExpectedExceptionClassifier,
                ++_nextSequence);
            _active.Add(task, registration);
            _totalTracked++;
            if (_sealed)
                _lateRegistrations++;
        }

        if (task.IsCompleted)
            Complete(registration, task);
        else
            task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(registration.OnCompleted);
    }

    internal void BeginTrackedOperation(
        object key,
        string operation,
        TaskObservationMode observationMode,
        Func<Exception, bool> shutdownExpectedExceptionClassifier)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(shutdownExpectedExceptionClassifier);
        if (!Enum.IsDefined(observationMode))
            throw new ArgumentOutOfRangeException(nameof(observationMode));

        lock (_gate)
        {
            if (_drainStarted && _active.Count == 0)
            {
                _rejectedRegistrations++;
                throw new InvalidOperationException(
                    $"Framework task '{operation}' cannot be registered after supervisor drain has completed.");
            }
            if (_active.ContainsKey(key))
            {
                throw new InvalidOperationException(
                    $"Framework task '{operation}' is already registered with this supervisor.");
            }

            FrameworkTaskRegistration registration;
            if (_registrationPool is { } pooled)
            {
                _registrationPool = pooled.NextPooled;
                pooled.NextPooled = null;
                _registrationPoolCount--;
                registration = pooled;
            }
            else
            {
                registration = new FrameworkTaskRegistration(this);
            }
            registration.Initialize(
                task: null,
                operation,
                observationMode,
                shutdownExpectedExceptionClassifier,
                ++_nextSequence);
            _active.Add(key, registration);
            _totalTracked++;
            if (_sealed)
                _lateRegistrations++;
        }
    }

    internal void CompleteTrackedOperation(object key, Exception? fault = null)
    {
        List<Exception>? unexpected = null;
        TaskCompletionSource<bool>? drained = null;
        string operation;
        lock (_gate)
        {
            if (!_active.Remove(key, out var registration))
                return;

            operation = registration.Operation;
            if (fault is not null && registration.ObservationMode == TaskObservationMode.FrameworkOwned)
            {
                if (fault is AggregateException aggregate)
                {
                    foreach (var inner in aggregate.Flatten().InnerExceptions)
                        RecordFailureLocked(registration, inner, ref unexpected);
                }
                else
                {
                    RecordFailureLocked(registration, fault, ref unexpected);
                }
            }

            if (_sealed && _active.Count == 0)
                drained = _drainSignal;

            registration.Clear();
            if (!_sealed && _registrationPoolCount < MaximumRetainedRegistrations)
            {
                registration.NextPooled = _registrationPool;
                _registrationPool = registration;
                _registrationPoolCount++;
            }
        }

        if (unexpected is not null && _unexpectedFaultObserver is not null)
        {
            for (var index = 0; index < unexpected.Count; index++)
            {
                try
                {
                    _unexpectedFaultObserver(operation, unexpected[index]);
                }
                catch
                {
                    // Diagnostics must never fault the continuation that observes the operation.
                }
            }
        }
        drained?.TrySetResult(true);
    }

    internal void Seal()
    {
        TaskCompletionSource<bool>? completed = null;
        lock (_gate)
        {
            if (_sealed)
                return;
            _sealed = true;
            if (_active.Count == 0)
                completed = _drainSignal;
        }
        completed?.TrySetResult(true);
    }

    internal Task DrainAsync()
    {
        Task signal;
        lock (_gate)
        {
            if (!_sealed)
            {
                throw new InvalidOperationException(
                    "Framework task supervision must be sealed before it can be drained.");
            }

            _drainStarted = true;
            _drainSignal ??= new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (_active.Count == 0)
                _drainSignal.TrySetResult(true);
            signal = _drainSignal.Task;
        }
        return DrainCoreAsync(signal);
    }

    internal FrameworkTaskSupervisorSnapshot CaptureSnapshot()
    {
        lock (_gate)
        {
            var operationCount = Math.Min(_active.Count, MaximumSnapshotOperations);
            var operations = new FrameworkTaskDiagnosticSnapshot[operationCount];
            var ordered = _active.Values
                .OrderBy(static registration => registration.Sequence)
                .Take(operationCount);
            var index = 0;
            var frameworkOwned = 0;
            var externallyObserved = 0;
            foreach (var registration in _active.Values)
            {
                if (registration.ObservationMode == TaskObservationMode.FrameworkOwned)
                    frameworkOwned++;
                else
                    externallyObserved++;
            }
            foreach (var registration in ordered)
            {
                operations[index++] = new FrameworkTaskDiagnosticSnapshot(
                    registration.Operation,
                    registration.ObservationMode,
                    registration.Task?.Status ?? TaskStatus.Running);
            }

            return new FrameworkTaskSupervisorSnapshot(
                _sealed,
                _drainStarted && _active.Count == 0,
                _totalTracked,
                _active.Count,
                frameworkOwned,
                externallyObserved,
                _failures.Count,
                _droppedFailures,
                _suppressedShutdownFailures,
                _lateRegistrations,
                _rejectedRegistrations,
                _active.Count - operationCount,
                operations);
        }
    }

    internal void Complete(FrameworkTaskRegistration registration, Task completedTask)
    {
        List<Exception>? unexpected = null;
        TaskCompletionSource<bool>? drained = null;
        string operation;
        lock (_gate)
        {
            if (!_active.Remove(completedTask))
                return;

            operation = registration.Operation;
            if (registration.ObservationMode == TaskObservationMode.FrameworkOwned)
            {
                if (completedTask.Exception is { } aggregate)
                {
                    foreach (var exception in aggregate.Flatten().InnerExceptions)
                        RecordFailureLocked(registration, exception, ref unexpected);
                }
                else if (completedTask.IsCanceled)
                {
                    RecordFailureLocked(
                        registration,
                        new TaskCanceledException(completedTask),
                        ref unexpected);
                }
            }
            else
            {
                _ = completedTask.Exception;
            }

            if (_sealed && _active.Count == 0)
                drained = _drainSignal;

            registration.Clear();
            if (!_sealed && _registrationPoolCount < MaximumRetainedRegistrations)
            {
                registration.NextPooled = _registrationPool;
                _registrationPool = registration;
                _registrationPoolCount++;
            }
        }

        if (unexpected is not null && _unexpectedFaultObserver is not null)
        {
            for (var index = 0; index < unexpected.Count; index++)
            {
                try
                {
                    _unexpectedFaultObserver(operation, unexpected[index]);
                }
                catch
                {
                    // Diagnostics must never fault the continuation that observes the task.
                }
            }
        }
        drained?.TrySetResult(true);
    }

    private void RecordFailureLocked(
        FrameworkTaskRegistration registration,
        Exception exception,
        ref List<Exception>? unexpected)
    {
        if (_sealed && registration.ShutdownExpectedExceptionClassifier(exception))
        {
            _suppressedShutdownFailures++;
            return;
        }

        (unexpected ??= []).Add(exception);
        if (_failures.Count < MaximumRetainedFailures)
            _failures.Add(ExceptionDispatchInfo.Capture(exception));
        else
        {
            _droppedFailures++;
            _pendingDroppedFailures++;
        }
    }

    private async Task DrainCoreAsync(Task signal)
    {
        await signal.ConfigureAwait(false);
        ExceptionDispatchInfo[] failures;
        int dropped;
        lock (_gate)
        {
            failures = [.. _failures];
            _failures.Clear();
            dropped = _pendingDroppedFailures;
            _pendingDroppedFailures = 0;
        }

        if (failures.Length == 0 && dropped == 0)
            return;
        if (failures.Length == 1 && dropped == 0)
            failures[0].Throw();

        var exceptions = new List<Exception>(failures.Length + (dropped == 0 ? 0 : 1));
        for (var index = 0; index < failures.Length; index++)
            exceptions.Add(failures[index].SourceException);
        if (dropped != 0)
        {
            exceptions.Add(new InvalidOperationException(
                $"Framework task supervision dropped {dropped} additional failures after reaching its bounded retention limit."));
        }
        throw new AggregateException(exceptions);
    }

    private static void ObserveRejectedTask(Task task)
    {
        _ = task.ContinueWith(
            static completedTask => _ = completedTask.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
