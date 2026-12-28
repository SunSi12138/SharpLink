namespace SharpLink.Runtime;

internal sealed partial class StreamManager
{
    private sealed partial class RequestDispatchers
    {
        private DispatcherEntry? _defaultDispatcher;
        private object NamedRouteGate => this;
        private int _registrations;
        private bool _removedEmpty;
        private bool _drained;

        // A lookup may return a container just before its last sibling unregisters.
        // Retry only an empty eviction. A request drain instead owns the terminal
        // result of any registration already holding this exact container.
        internal bool TryBeginRegistration()
        {
            lock (NamedRouteGate)
            {
                if (_removedEmpty)
                    return false;
                _registrations++;
                return true;
            }
        }

        internal void RemoveIfEmpty(StripedLongMap<RequestDispatchers> routes, long requestId,
            bool endRegistration = false)
        {
            lock (NamedRouteGate)
            {
                if (endRegistration)
                    _registrations--;
                if (_registrations == 0 && !_drained && !_removedEmpty &&
                    _defaultDispatcher is null &&
                    _namedRoutes is null or Dictionary<ushort, DispatcherEntry> { Count: 0 })
                {
                    // The map never enters a request gate while holding a stripe.
                    _removedEmpty = routes.TryRemove(requestId, this);
                }
            }
        }

        public bool TryAttachPreAdmission(
            ushort streamId,
            IStreamDispatcher dispatcher,
            out DispatcherEntry? completed)
        {
            completed = null;
            if (!TryAcquire(streamId, out var entry))
                return false;
            var mailbox = entry.Dispatcher as PreAdmissionStreamDispatcher;
            bool alreadyCompleted;
            try
            {
                if (mailbox is null || !mailbox.TryBeginAttach(dispatcher, out alreadyCompleted))
                    return false;
            }
            finally
            {
                entry.Release();
            }

            // The mailbox owns attachment until replay finishes. A synchronous terminal
            // callback during replay can safely join the parent request at this point.
            mailbox.FinishAttach(dispatcher);
            if (alreadyCompleted)
                completed = entry;
            return true;
        }

        public DispatcherEntry? GetForCompletion(ushort streamId)
        {
            if (streamId == 0)
                return Volatile.Read(ref _defaultDispatcher);
            lock (NamedRouteGate)
                return GetNamedUnderGate(streamId);
        }

        public bool TryAcquire(ushort streamId, out DispatcherEntry entry)
        {
            if (streamId != 0)
            {
                lock (NamedRouteGate)
                {
                    var namedEntry = GetNamedUnderGate(streamId);
                    if (namedEntry is not null && namedEntry.TryAcquire())
                    {
                        entry = namedEntry;
                        return true;
                    }
                    entry = null!;
                    return false;
                }
            }

            var defaultEntry = Volatile.Read(ref _defaultDispatcher);
            if (defaultEntry is not null && defaultEntry.TryAcquire())
            {
                entry = defaultEntry;
                return true;
            }

            entry = null!;
            return false;
        }

        public bool TryRemove(ushort streamId, out DispatcherEntry entry, DispatcherEntry? expected = null)
        {
            if (streamId == 0)
            {
                var removed = expected is null
                    ? Interlocked.Exchange(ref _defaultDispatcher, null)
                    : Interlocked.CompareExchange(ref _defaultDispatcher, null, expected);
                if (removed is null || (expected is not null && !ReferenceEquals(removed, expected)))
                {
                    entry = default!;
                    return false;
                }

                removed.Close();
                entry = removed;
                return true;
            }

            lock (NamedRouteGate)
            {
                if (RemoveNamedUnderGate(streamId, expected) is { } removed)
                {
                    removed.Close();
                    entry = removed;
                    return true;
                }
                entry = default!;
                return false;
            }
        }

        public int CompleteAll(Exception? exception, ref List<Exception>? failures)
        {
            var entries = TakeAllForDrain(exception);
            for (var index = 0; index < entries.Length; index++)
                CompleteEntry(entries[index].Entry, exception, ref failures);
            return entries.Length;
        }

        private static void CompleteEntry(
            DispatcherEntry entry,
            Exception? exception,
            ref List<Exception>? failures)
        {
            try
            {
                entry.Dispatcher.Complete(exception);
            }
            catch (Exception completionException)
            {
                (failures ??= []).Add(completionException);
            }
            try
            {
                entry.Detach();
            }
            catch (Exception detachException)
            {
                (failures ??= []).Add(detachException);
            }
        }
    }
}
