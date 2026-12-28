namespace SharpLink.Runtime;

internal sealed partial class StreamManager
{
    private const ushort FirstInputStreamId = 1;
    private const ushort SecondInputStreamId = 2;

    // Only the second input needs a sibling slot. This link is routing metadata
    // protected by NamedRouteGate, cleared on removal, promotion and drain.
    private sealed class SecondInputEntry(IStreamDispatcher dispatcher) : DirectEntry(dispatcher)
    {
        internal override bool IsSecondInput => true;
        internal override DispatcherEntry? First { get; set; }
    }

    private sealed partial class RequestDispatchers
    {
        // While live: the first input alone, the second with an optional first,
        // or a dictionary for other IDs. After drain the slot holds the terminal
        // exception for registrations that still own this request generation.
        private object? _namedRoutes;
        private Exception? DrainError => _drained ? (Exception?)_namedRoutes : null;

        private DispatcherEntry? GetNamedUnderGate(ushort streamId)
            => _namedRoutes switch
            {
                DispatcherEntry { IsSecondInput: true } second => streamId switch
                {
                    FirstInputStreamId => second.First,
                    SecondInputStreamId => second,
                    _ => null
                },
                DispatcherEntry first when streamId == FirstInputStreamId => first,
                Dictionary<ushort, DispatcherEntry> named => named.GetValueOrDefault(streamId),
                _ => null
            };

        private DispatcherEntry? RemoveNamedUnderGate(ushort streamId, DispatcherEntry? expected = null)
        {
            if (_namedRoutes is Dictionary<ushort, DispatcherEntry> named)
            {
                if (expected is not null && !ReferenceEquals(named.GetValueOrDefault(streamId), expected))
                    return null;
                return named.Remove(streamId, out var removed) ? removed : null;
            }

            var entry = GetNamedUnderGate(streamId);
            if (entry is null || (expected is not null && !ReferenceEquals(entry, expected)))
                return null;

            if (_namedRoutes is DispatcherEntry { IsSecondInput: true } second)
            {
                if (streamId == SecondInputStreamId)
                    _namedRoutes = second.First;
                second.First = null;
            }
            else
                _namedRoutes = null;
            return entry;
        }

        public bool TryRegister(ushort streamId, DispatcherEntry entry, out bool drained, out Exception? error)
        {
            lock (NamedRouteGate)
            {
                drained = _drained;
                error = DrainError;
                if (drained)
                    return false;
                if (streamId == 0)
                    return Interlocked.CompareExchange(ref _defaultDispatcher, entry, null) is null;
                if (_namedRoutes is Dictionary<ushort, DispatcherEntry> named)
                    return named.TryAdd(streamId, entry);
                if (GetNamedUnderGate(streamId) is not null)
                    return false;

                if (streamId == FirstInputStreamId)
                {
                    if (_namedRoutes is DispatcherEntry { IsSecondInput: true } sibling)
                        sibling.First = entry;
                    else
                        _namedRoutes = entry;
                    return true;
                }
                if (entry.IsSecondInput)
                {
                    entry.First = _namedRoutes as DispatcherEntry;
                    _namedRoutes = entry;
                    return true;
                }

                var promoted = new Dictionary<ushort, DispatcherEntry>();
                if (GetNamedUnderGate(FirstInputStreamId) is { } first)
                    promoted.Add(FirstInputStreamId, first);
                var pair = _namedRoutes is DispatcherEntry { IsSecondInput: true } second ? second : null;
                if (pair is not null)
                    promoted.Add(SecondInputStreamId, pair);
                promoted.Add(streamId, entry);
                _namedRoutes = promoted;
                if (pair is not null)
                    pair.First = null;
                return true;
            }
        }

        internal bool CanReserveRoute(ushort streamId, bool ignoreExisting, out Exception? terminal)
        {
            lock (NamedRouteGate)
            {
                terminal = DrainError;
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
                if (_drained)
                    return default;
                var second = _namedRoutes is DispatcherEntry { IsSecondInput: true } pair ? pair : null;
                var first = second is null ? _namedRoutes as DispatcherEntry : second.First;
                var named = _namedRoutes as Dictionary<ushort, DispatcherEntry>;
                _drained = true;
                _namedRoutes = error;
                var defaultDispatcher = Interlocked.Exchange(ref _defaultDispatcher, null);
                defaultDispatcher?.Close();
                var count = (defaultDispatcher is null ? 0 : 1) +
                    (named is not null ? named.Count : (first is not null ? 1 : 0) + (second is not null ? 1 : 0));
                var entries = new RequestDrainEntries(count);
                var index = 0;
                if (defaultDispatcher is not null)
                    entries[index++] = new RequestDrainEntry(0, defaultDispatcher);
                if (named is not null)
                {
                    foreach (var route in named)
                    {
                        route.Value.Close();
                        entries[index++] = new RequestDrainEntry(route.Key, route.Value);
                    }
                    named.Clear();
                }
                else
                {
                    if (first is not null)
                    {
                        first.Close();
                        entries[index++] = new RequestDrainEntry(FirstInputStreamId, first);
                    }
                    if (second is not null)
                    {
                        second.Close();
                        entries[index++] = new RequestDrainEntry(SecondInputStreamId, second);
                        second.First = null;
                    }
                }
                return entries;
            }
        }
    }
}
