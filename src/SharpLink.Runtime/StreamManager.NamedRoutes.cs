namespace SharpLink.Runtime;

internal sealed partial class StreamManager
{
    private sealed partial class RequestDispatchers
    {
        private const ushort FirstInputStreamId = 1;
        private const ushort SecondInputStreamId = 2;

        // Generated inputs start at streams 1 and 2. Keep both inline without a
        // dictionary until a third or non-contiguous named route needs one. The
        // default stream still uses its own lock-free slot; named routes use this monitor.
        private object? _namedRoutes;
        private DispatcherEntry? _secondNamedRoute;

        private DispatcherEntry? GetNamedUnderGate(ushort streamId)
        {
            if (_namedRoutes is Dictionary<ushort, DispatcherEntry> named)
                return named.GetValueOrDefault(streamId);
            if (streamId == FirstInputStreamId)
                return _namedRoutes as DispatcherEntry;
            if (streamId == SecondInputStreamId)
                return _secondNamedRoute;
            return null;
        }

        private DispatcherEntry? RemoveNamedUnderGate(ushort streamId, DispatcherEntry? expected = null)
        {
            if (_namedRoutes is Dictionary<ushort, DispatcherEntry> named)
            {
                if (expected is not null && !ReferenceEquals(named.GetValueOrDefault(streamId), expected))
                    return null;
                return named.Remove(streamId, out var entry) ? entry : null;
            }

            if (streamId == FirstInputStreamId)
            {
                if (_namedRoutes is not DispatcherEntry first ||
                    (expected is not null && !ReferenceEquals(first, expected)))
                    return null;
                _namedRoutes = null;
                return first;
            }

            if (streamId == SecondInputStreamId)
            {
                if (_secondNamedRoute is not { } second ||
                    (expected is not null && !ReferenceEquals(second, expected)))
                    return null;
                _secondNamedRoute = null;
                return second;
            }

            return null;
        }

        public bool TryRegister(ushort streamId, DispatcherEntry entry, out bool drained, out Exception? error)
        {
            lock (NamedRouteGate)
            {
                drained = _drained;
                error = _drainError;
                if (drained)
                    return false;
                if (streamId == 0)
                    return Interlocked.CompareExchange(ref _defaultDispatcher, entry, null) is null;
                if (GetNamedUnderGate(streamId) is not null)
                    return false;
                if (_namedRoutes is not Dictionary<ushort, DispatcherEntry> named)
                {
                    if (streamId == FirstInputStreamId)
                    {
                        _namedRoutes = entry;
                        return true;
                    }
                    if (streamId == SecondInputStreamId)
                    {
                        _secondNamedRoute = entry;
                        return true;
                    }

                    named = new();
                    if (_namedRoutes is DispatcherEntry first)
                        named.Add(FirstInputStreamId, first);
                    if (_secondNamedRoute is { } second)
                    {
                        named.Add(SecondInputStreamId, second);
                        _secondNamedRoute = null;
                    }
                    named.Add(streamId, entry);
                    _namedRoutes = named;
                }
                else
                {
                    named.Add(streamId, entry);
                }
                return true;
            }
        }

        internal bool CanReserveRoute(ushort streamId, bool ignoreExisting, out Exception? terminal)
        {
            lock (NamedRouteGate)
            {
                terminal = _drainError;
                return !_drained && (!ignoreExisting || GetNamedUnderGate(streamId) is null);
            }
        }

        internal RequestDrainEntries CaptureInputsForAbandonment(int count)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, (int)ushort.MaxValue);
            lock (NamedRouteGate)
            {
                if (_drained)
                    return default;
                // Capture identities, never dispatch leases. Any callback may join
                // the parent, remove a sibling or reuse its numeric stream ID.
                var inputs = new RequestDrainEntries(count);
                for (var index = 0; index < count; index++)
                {
                    var streamId = (ushort)(index + 1);
                    if (GetNamedUnderGate(streamId) is { } entry)
                        inputs[index] = new RequestDrainEntry(streamId, entry);
                }
                return inputs;
            }
        }

        public RequestDrainEntries TakeAllForDrain(Exception? error)
        {
            lock (NamedRouteGate)
            {
                _drained = true;
                _drainError = error;
                var defaultDispatcher = Interlocked.Exchange(ref _defaultDispatcher, null);
                defaultDispatcher?.Close();
                var first = _namedRoutes as DispatcherEntry;
                var second = _secondNamedRoute;
                var named = _namedRoutes as Dictionary<ushort, DispatcherEntry>;
                var count = (defaultDispatcher is null ? 0 : 1) +
                    (named is not null ? named.Count : (first is not null ? 1 : 0) + (second is not null ? 1 : 0));
                var entries = new RequestDrainEntries(count);
                var index = 0;
                if (defaultDispatcher is not null)
                    entries[index++] = new RequestDrainEntry(0, defaultDispatcher);
                if (named is not null)
                {
                    foreach (var pair in named)
                    {
                        pair.Value.Close();
                        entries[index++] = new RequestDrainEntry(pair.Key, pair.Value);
                    }
                    named.Clear();
                }
                else
                {
                    if (first is not null)
                    {
                        first.Close();
                        entries[index++] = new RequestDrainEntry(FirstInputStreamId, first);
                        _namedRoutes = null;
                    }
                    if (second is not null)
                    {
                        second.Close();
                        entries[index++] = new RequestDrainEntry(SecondInputStreamId, second);
                        _secondNamedRoute = null;
                    }
                }
                return entries;
            }
        }
    }
}
