// Diagnostic-only source copied into a detached runtime worktree.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace SharpLink.Runtime;

internal readonly record struct C03MissObservation(
    long Timestamp, int Retained, int Active, int Pending, int Returning, int PeakActive);

internal readonly record struct C03WriterMiss(
    long Ordinal, C03MissObservation Observation, long ShellBytes, long ActivationBytes);

internal sealed record C03PoolSnapshot(
    bool TracksOwnership, int Retained, int Active, int Pending, int Returning, int PeakActive,
    long RentStarts, long RentSucceeded, long Returned, long DirectReleased, long Drops, long Drained,
    long OwnershipMismatches, long LeaseTicks, long MaxLeaseTicks, long PublicationTicks, long MaxPublicationTicks,
    long NewWriters, long ShellBytes, long ActivationBytes, C03WriterMiss[] Misses, long LostMisses);

internal sealed class C03PoolProbe
{
    private readonly bool _inventory;
    private readonly Lock _missGate = new();
    private readonly List<C03WriterMiss> _misses = new(512);
    private long _newWriters, _shellBytes, _activationBytes, _lostMisses;
    private int _active, _pending, _returning, _peak;
    private long _rentStarts, _rentSucceeded, _returned, _directReleased, _drops, _drained;
    private long _mismatches, _leaseTicks, _maxLeaseTicks, _publicationTicks, _maxPublicationTicks;

    internal C03PoolProbe(bool inventory) => _inventory = inventory;

    internal void StartRent()
    {
        Interlocked.Increment(ref _rentStarts);
        Interlocked.Increment(ref _pending);
    }

    internal void FinishRent()
    {
        var active = Interlocked.Increment(ref _active);
        Max(ref _peak, active);
        Interlocked.Increment(ref _rentSucceeded);
    }

    internal void EndRent() => Interlocked.Decrement(ref _pending);

    internal long BeginReturn()
    {
        Interlocked.Increment(ref _returning);
        return Stopwatch.GetTimestamp();
    }

    internal void EndReturn(long start)
    {
        var elapsed = Stopwatch.GetTimestamp() - start;
        Interlocked.Add(ref _publicationTicks, elapsed);
        Max(ref _maxPublicationTicks, elapsed);
        Interlocked.Decrement(ref _returning);
    }

    internal void EndLease(bool toPool, long start)
    {
        var elapsed = Stopwatch.GetTimestamp() - start;
        if (toPool)
            Interlocked.Increment(ref _returned);
        else
            Interlocked.Increment(ref _directReleased);
        Interlocked.Add(ref _leaseTicks, elapsed);
        Max(ref _maxLeaseTicks, elapsed);
        Interlocked.Decrement(ref _active);
    }

    internal void Drop() => Interlocked.Increment(ref _drops);
    internal void Drain() => Interlocked.Increment(ref _drained);
    internal void Mismatch() => Interlocked.Increment(ref _mismatches);

    internal C03MissObservation ObserveMiss(int retained)
        => new(Stopwatch.GetTimestamp(), retained, Volatile.Read(ref _active),
            Volatile.Read(ref _pending), Volatile.Read(ref _returning), Volatile.Read(ref _peak));

    internal void RecordNew(C03MissObservation observation, long shell, long activation)
    {
        // No instrumentation lock on a successful first dequeue.
        lock (_missGate)
        {
            var ordinal = ++_newWriters;
            _shellBytes += shell;
            _activationBytes += activation;
            if (_misses.Count < _misses.Capacity)
                _misses.Add(new(ordinal, observation, shell, activation));
            else
                _lostMisses++;
        }
    }

    internal C03PoolSnapshot Capture(int retained)
    {
        lock (_missGate)
            return new(_inventory, retained, Volatile.Read(ref _active), Volatile.Read(ref _pending),
                Volatile.Read(ref _returning), Volatile.Read(ref _peak),
                Volatile.Read(ref _rentStarts), Volatile.Read(ref _rentSucceeded),
                Volatile.Read(ref _returned), Volatile.Read(ref _directReleased),
                Volatile.Read(ref _drops), Volatile.Read(ref _drained), Volatile.Read(ref _mismatches),
                Volatile.Read(ref _leaseTicks), Volatile.Read(ref _maxLeaseTicks),
                Volatile.Read(ref _publicationTicks), Volatile.Read(ref _maxPublicationTicks),
                _newWriters, _shellBytes, _activationBytes, _misses.ToArray(), _lostMisses);
    }

    private static void Max(ref int target, int value)
    {
        var seen = Volatile.Read(ref target);
        while (value > seen)
        {
            var prior = Interlocked.CompareExchange(ref target, value, seen);
            if (prior == seen)
                return;
            seen = prior;
        }
    }

    private static void Max(ref long target, long value)
    {
        var seen = Volatile.Read(ref target);
        while (value > seen)
        {
            var prior = Interlocked.CompareExchange(ref target, value, seen);
            if (prior == seen)
                return;
            seen = prior;
        }
    }
}

internal readonly record struct C03ReadEvent(
    long Ordinal, long Timestamp, string Site, long Bytes, bool CompletedSynchronously);

internal sealed record C03ReadSnapshot(string InnerType, long AllocatingScopes, long Bytes,
    C03ReadEvent[] Events, long LostEvents);

internal sealed class C03ReadProbe
{
    private readonly Lock _gate = new();
    private readonly List<C03ReadEvent> _events = new(4096);
    private long _scopes, _bytes, _lost;

    internal void Record(string site, long bytes, bool completed)
    {
        if (bytes <= 0)
            return;
        lock (_gate)
        {
            var ordinal = ++_scopes;
            _bytes += bytes;
            if (_events.Count < _events.Capacity)
                _events.Add(new(ordinal, Stopwatch.GetTimestamp(), site, bytes, completed));
            else
                _lost++;
        }
    }

    internal C03ReadSnapshot Capture(string innerType)
    {
        lock (_gate)
            return new(innerType, _scopes, _bytes, _events.ToArray(), _lost);
    }
}

internal sealed record C03ArrayRentSnapshot(
    long ActivationCalls, long ActivationAllocatingScopes, long ActivationBytes, long Activation1048Scopes,
    long GrowthCalls, long GrowthAllocatingScopes, long GrowthBytes, long Growth1048Scopes);

internal static class C03ArrayRentProbe
{
    private static long s_activationCalls, s_activationScopes, s_activationBytes, s_activation1048;
    private static long s_growthCalls, s_growthScopes, s_growthBytes, s_growth1048;

    internal static void Record(bool growth, long bytes)
    {
        if (growth)
        {
            Interlocked.Increment(ref s_growthCalls);
            if (bytes > 0)
            {
                Interlocked.Increment(ref s_growthScopes);
                Interlocked.Add(ref s_growthBytes, bytes);
                if (bytes == 1048)
                    Interlocked.Increment(ref s_growth1048);
            }
        }
        else
        {
            Interlocked.Increment(ref s_activationCalls);
            if (bytes > 0)
            {
                Interlocked.Increment(ref s_activationScopes);
                Interlocked.Add(ref s_activationBytes, bytes);
                if (bytes == 1048)
                    Interlocked.Increment(ref s_activation1048);
            }
        }
    }

    internal static C03ArrayRentSnapshot Capture()
        => new(Volatile.Read(ref s_activationCalls), Volatile.Read(ref s_activationScopes),
            Volatile.Read(ref s_activationBytes), Volatile.Read(ref s_activation1048),
            Volatile.Read(ref s_growthCalls), Volatile.Read(ref s_growthScopes),
            Volatile.Read(ref s_growthBytes), Volatile.Read(ref s_growth1048));
}

internal sealed record C03ResidualSnapshot(
    C03PoolSnapshot ClientPool, C03PoolSnapshot ServerPool,
    C03ReadSnapshot ClientRead, C03ReadSnapshot ServerRead,
    C03ArrayRentSnapshot ArrayRents, long TimestampFrequency);
