using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

/// <summary>
/// A single publisher issues a bounded wave of ordinary generated OneWay calls
/// without waiting between submissions. Each receipt has its own continuation.
/// </summary>
internal sealed class OneWayBurst
{
    private readonly ILocalModes _proxy;
    private readonly Receipt[] _slots;
    private readonly object _waveGate = new();
    private int _remaining;
    private bool _waveConsumed;

    internal OneWayBurst(int width, ILocalModes proxy)
    {
        _proxy = proxy;
        _slots = new Receipt[width];
        for (var i = 0; i < width; i++)
            _slots[i] = new(this);
    }

    internal Workers.Outcomes Run(int waves, bool invoke, bool latency)
    {
        if (!invoke)
            return new(waves * _slots.Length, 0, 0, 0, 0, 0, null);

        foreach (var slot in _slots)
            slot.Reset(latency);

        for (var wave = 0; wave < waves; wave++)
        {
            lock (_waveGate)
                _waveConsumed = false;
            Volatile.Write(ref _remaining, _slots.Length);

            for (var i = 0; i < _slots.Length; i++)
                _slots[i].Publish(_proxy, wave * _slots.Length + i, latency);

            lock (_waveGate)
                while (!_waveConsumed)
                    if (!Monitor.Wait(_waveGate, TimeSpan.FromSeconds(65)) && !_waveConsumed)
                        throw new TimeoutException("The issued wave did not consume every physical receipt.");
        }

        var summary = new Workers.Outcomes();
        foreach (var slot in _slots)
            summary = new(summary.Completed + slot.Completed, summary.Success + slot.Success,
                0, 0, summary.ClientPending + slot.Pending, 0, summary.Error ?? slot.Error);
        return summary;
    }

    internal int[] Histogram()
    {
        var merged = new int[LatencyHistogram.BucketCount];
        foreach (var slot in _slots)
            for (var i = 0; i < merged.Length; i++)
                merged[i] += slot.Bins[i];
        return merged;
    }

    private void Consumed()
    {
        // Publisher resets the next wave only after the last completion has
        // signalled and exited this lock. Slot state is already final then.
        if (Interlocked.Decrement(ref _remaining) != 0)
            return;
        lock (_waveGate)
        {
            _waveConsumed = true;
            Monitor.Pulse(_waveGate);
        }
    }

    private sealed class Receipt
    {
        private readonly OneWayBurst _owner;
        private readonly Action _complete;
        private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _wait;
        private long _start;
        internal int[] Bins { get; } = new int[LatencyHistogram.BucketCount];
        internal int Completed, Success, Pending;
        internal Exception? Error;

        internal Receipt(OneWayBurst owner)
        {
            _owner = owner;
            _complete = Complete;
        }

        internal void Reset(bool latency)
        {
            Completed = Success = Pending = 0;
            Error = null;
            if (latency)
                Array.Clear(Bins);
        }

        internal void Publish(ILocalModes proxy, int payload, bool latency)
        {
            try
            {
                _start = latency ? Stopwatch.GetTimestamp() : 0;
                ValueTask emission = proxy.PublishTimedValueAsync(payload);
                _wait = emission.ConfigureAwait(false).GetAwaiter();
                if (!_wait.IsCompleted)
                {
                    Pending++;
                    _wait.UnsafeOnCompleted(_complete);
                    return;
                }
            }
            catch (Exception error)
            {
                Error ??= error;
                Finish();
                return;
            }
            Complete();
        }

        private void Complete()
        {
            try
            {
                _wait.GetResult();
                if (_start != 0)
                    Bins[LatencyHistogram.Index(Stopwatch.GetTimestamp() - _start)]++;
                Success++;
            }
            catch (Exception error) { Error ??= error; }
            finally { Finish(); }
        }

        private void Finish()
        {
            _wait = default;
            Completed++;
            _owner.Consumed();
        }
    }
}
