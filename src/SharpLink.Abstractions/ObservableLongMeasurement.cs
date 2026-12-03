using System.Collections;
using System.Diagnostics.Metrics;

namespace SharpLink.Abstractions;

/// <summary>
/// An untagged, single-value observable sequence. The scalar ObservableInstrument
/// callback overloads allocate a one-element array and its interface enumerator on
/// each poll. The enumerable overload lets the runtime enumerate this stable source.
/// </summary>
/// <remarks>
/// Each enumeration captures a fresh value, not a shared mutable measurement array.
/// The enumerator stays leased until the runtime's foreach disposes it, including
/// when a listener throws or performs a nested poll. Concurrent polling threads
/// cannot share an in-use enumerator. The bounded per-thread cache retains no
/// counter, delegate, listener or collectible type; cold threads or deeper nesting
/// can allocate, but never truncate or overwrite a measurement.
/// </remarks>
internal sealed class ObservableLongMeasurement(Func<long> read) : IEnumerable<Measurement<long>>
{
    internal IEnumerable<Measurement<long>> Observe() => this;

    public IEnumerator<Measurement<long>> GetEnumerator() => Enumerator.Rent(read());

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class Enumerator : IEnumerator<Measurement<long>>
    {
        private const int MaximumCachedPerThread = 4;

        [ThreadStatic]
        private static Enumerator? t_available;
        [ThreadStatic]
        private static int t_availableCount;

        private Enumerator? _next;
        private Measurement<long> _measurement;
        private byte _state; // 0: before; 1: current; 2: exhausted; 3: disposed.

        internal static Enumerator Rent(long value)
        {
            var enumerator = t_available;
            if (enumerator is null)
            {
                enumerator = new Enumerator();
            }
            else
            {
                t_available = enumerator._next;
                t_availableCount--;
                enumerator._next = null;
            }

            enumerator._measurement = new Measurement<long>(value);
            enumerator._state = 0;
            return enumerator;
        }

        public Measurement<long> Current => _state == 1
            ? _measurement
            : throw new InvalidOperationException("The observable enumerator has no current measurement.");

        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (_state == 0)
            {
                _state = 1;
                return true;
            }

            if (_state == 1)
                _state = 2;
            return false;
        }

        public void Reset() => throw new NotSupportedException();

        public void Dispose()
        {
            if (_state == 3)
                return;

            _state = 3;
            _measurement = default;
            if (t_availableCount >= MaximumCachedPerThread)
                return;

            _next = t_available;
            t_available = this;
            t_availableCount++;
        }
    }
}
