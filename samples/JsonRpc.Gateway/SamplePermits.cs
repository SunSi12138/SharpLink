using System.Diagnostics.Metrics;
using SharpLink.Abstractions;

namespace JsonRpc.Gateway;

// The scripted scenarios run one at a time against an otherwise idle process.
// The meter is process-wide and must never be used for per-peer admission.
internal sealed class SamplePermits : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly Lock _gate = new();
    private long _active;
    private TaskCompletionSource<int>? _waiting;

    internal SamplePermits()
    {
        var meter = SharpLinkTelemetry.Meter;
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter == meter &&
                instrument.Name == "sharplink.admission.permits.active")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, delta, _, _) => Record(delta));
        _listener.Start();
    }

    private void Record(long delta)
    {
        lock (_gate)
        {
            _active += delta;
            if (_active != 1) return;
            _waiting?.TrySetResult(1);
            _waiting = null;
        }
    }

    internal ValueTask<int> WaitUntilAloneAsync(CancellationToken cancellationToken)
    {
        // The probe holds one of the two permits. A cancelled stream may still
        // own the other until the handler and its enumerator have exited.
        lock (_gate)
        {
            if (_active == 1) return ValueTask.FromResult(1);
            if (_active != 2)
                throw new InvalidOperationException($"Unexpected active permit count {_active}.");
            _waiting ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(_waiting.Task.WaitAsync(cancellationToken));
        }
    }

    public void Dispose() => _listener.Dispose();
}
