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

        public bool TryRegister(ushort streamId, IStreamDispatcher dispatcher)
        {
            if (streamId == 0)
            {
                var entry = new DispatcherEntry(dispatcher);
                return Interlocked.CompareExchange(ref _defaultDispatcher, entry, null) is null;
            }

            lock (NamedRouteGate)
            {
                if (GetNamedUnderGate(streamId) is not null)
                    return false;
                var entry = new DispatcherEntry(dispatcher);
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

        public RequestDrainEntry[] TakeAllForDrain()
        {
            var defaultDispatcher = Interlocked.Exchange(ref _defaultDispatcher, null);
            defaultDispatcher?.Close();

            lock (NamedRouteGate)
            {
                var first = _namedRoutes as DispatcherEntry;
                var second = _secondNamedRoute;
                var named = _namedRoutes as Dictionary<ushort, DispatcherEntry>;
                var count = (defaultDispatcher is null ? 0 : 1) +
                    (named is not null ? named.Count : (first is not null ? 1 : 0) + (second is not null ? 1 : 0));
                var entries = count == 0 ? [] : new RequestDrainEntry[count];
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

        public int CompleteAll(Exception? exception, ref List<Exception>? failures)
        {
            var defaultDispatcher = Interlocked.Exchange(ref _defaultDispatcher, null);
            if (defaultDispatcher is not null)
            {
                defaultDispatcher.Close();
                CompleteEntry(defaultDispatcher, exception, ref failures);
            }
            var count = defaultDispatcher is null ? 0 : 1;

            DispatcherEntry? first = null;
            DispatcherEntry? second = null;
            DispatcherEntry[] entries = [];
            lock (NamedRouteGate)
            {
                if (_namedRoutes is Dictionary<ushort, DispatcherEntry> named)
                {
                    entries = [.. named.Values];
                    named.Clear();
                }
                else
                {
                    if (_namedRoutes is DispatcherEntry inline)
                    {
                        first = inline;
                        _namedRoutes = null;
                    }
                    if (_secondNamedRoute is { } inlineSecond)
                    {
                        second = inlineSecond;
                        _secondNamedRoute = null;
                    }
                }
            }
            if (first is not null)
            {
                first.Close();
                CompleteEntry(first, exception, ref failures);
                count++;
            }
            if (second is not null)
            {
                second.Close();
                CompleteEntry(second, exception, ref failures);
                count++;
            }
            foreach (var entry in entries)
            {
                entry.Close();
                CompleteEntry(entry, exception, ref failures);
            }
            return count + entries.Length;
        }

        public bool IsEmpty
        {
            get
            {
                if (Volatile.Read(ref _defaultDispatcher) is not null)
                    return false;
                lock (NamedRouteGate)
                    return _defaultDispatcher is null &&
                        _secondNamedRoute is null &&
                        _namedRoutes is null or Dictionary<ushort, DispatcherEntry> { Count: 0 };
            }
        }
    }
}
