namespace SharpLink.Runtime;

internal sealed partial class FrameworkTaskSupervisor
{
    // A generated producer returns one consumable receipt. Register before
    // attaching the observer and hold the entry until GetResult physically exits.
    internal void TrackOwnedSource(
        ValueTask operation, string name, Func<Exception, bool> shutdownExpectedExceptionClassifier)
    {
        // A default receipt is already physically complete and has no source to
        // consume. Keep the original accounting/reject checks without a new entry.
        if (operation.Equals(default(ValueTask)))
        {
            Track(Task.CompletedTask, name, TaskObservationMode.FrameworkOwned, shutdownExpectedExceptionClassifier);
            return;
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(shutdownExpectedExceptionClassifier);
        SourceRegistration? registration;
        lock (_gate)
        {
            if (_drainStarted && _active.Count == 0)
            {
                _rejectedRegistrations++;
                registration = null;
            }
            else
            {
                registration = new SourceRegistration(
                    this, operation, name, shutdownExpectedExceptionClassifier, ++_nextSequence);
                _active.Add(registration, registration);
                _totalTracked++;
                if (_sealed)
                    _lateRegistrations++;
            }
        }

        if (registration is null)
        {
            _ = ObserveRejectedSourceAsync(operation);
            throw new InvalidOperationException(
                $"Framework task '{name}' cannot be registered after supervisor drain has completed.");
        }
        registration.Attach();
    }

    private void CompleteSource(SourceRegistration registration, Exception? failure)
    {
        List<Exception>? unexpected = null;
        TaskCompletionSource<bool>? drained = null;
        lock (_gate)
        {
            if (!_active.Remove(registration))
                return;
            if (failure is AggregateException aggregate)
            {
                foreach (var inner in aggregate.Flatten().InnerExceptions)
                    RecordFailureLocked(registration, inner, ref unexpected);
            }
            else if (failure is not null)
            {
                if (failure is OperationCanceledException canceled and not TaskCanceledException)
                    failure = new TaskCanceledException(null, null, canceled.CancellationToken);
                RecordFailureLocked(registration, failure, ref unexpected);
            }
            if (_sealed && _active.Count == 0)
                drained = _drainSignal;
        }
        NotifyFinished(registration, unexpected, drained);
    }

    private static async Task ObserveRejectedSourceAsync(ValueTask operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch { } // Rejection has already selected the caller's error.
    }

    private sealed class SourceRegistration(
        FrameworkTaskSupervisor supervisor,
        ValueTask operation,
        string name,
        Func<Exception, bool> shutdownExpectedExceptionClassifier,
        long sequence)
        : FrameworkOperationRegistration(
            supervisor, name, TaskObservationMode.FrameworkOwned, shutdownExpectedExceptionClassifier, sequence)
    {
        // Diagnostics must not inspect a source token concurrently with
        // GetResult, which can already be returning the box to the CLR cache.
        internal override TaskStatus Status => TaskStatus.WaitingForActivation;

        internal void Attach()
        {
            var awaiter = operation.ConfigureAwait(false).GetAwaiter();
            if (awaiter.IsCompleted)
                Observe();
            else
                awaiter.OnCompleted(Observe); // Retain the existing observer's execution context.
        }

        private void Observe()
        {
            Exception? failure = null;
            try { operation.GetAwaiter().GetResult(); }
            catch (Exception exception) { failure = exception; }
            Supervisor.CompleteSource(this, failure);
        }
    }
}
