using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace SharpLink.Transport.Quic.Tests;

// One server per client run. No request data or credentials are retained.
internal sealed class ProbeLedger(int? measuredCount)
{
    private readonly Lock _gate = new();
    private readonly HashSet<int> _started = [];
    private readonly List<Receipt> _completed = [];
    private int _active;
    private int _duplicates;
    private int _late;
    private bool _stopping;
    private int _measured;
    private ProbeCpu.StartPoint? _start;
    private ProbeCpu _cpu;

    internal readonly record struct Receipt(int Id, string Method, string SessionId,
        int LeftItems, int RightItems, int OutputItems, long Started, long Finished);

    internal sealed record Report(int Started, int Duplicates, int Late, int ActiveAtStop,
        int Active, int Incomplete, long Forced, Receipt[] Calls, ProbeCpu Cpu)
    {
        public ProbeIo.Report[]? Io { get; init; }
        public string Runtime => Environment.Version.ToString();
        public long ClockHz => Stopwatch.Frequency;
        public ProbeWindow? Window => ProbeWindow.Selected;

        public bool Drained => Duplicates == 0 && Late == 0 && ActiveAtStop == 0 &&
            Active == 0 && Incomplete == 0 && Forced == 0;
    }

    internal sealed class Call(ProbeLedger owner, int id, string method, string sessionId) : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private Receipt? _receipt;

        internal void Complete(int left = 0, int right = 0, int output = 0)
            => _receipt = new Receipt(id, method, sessionId, left, right, output, _started,
                Stopwatch.GetTimestamp());

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_receipt is { } receipt)
                {
                    owner._completed.Add(receipt);
                    if (id >= 0)
                        owner.MeasuredCallCompleted();
                }
                owner._active--;
            }
        }
    }

    // Both boundaries run under the existing ledger lock. The last completion
    // may be any operation, regardless of its ID or the order of dispatch.
    private void MeasuredCallCompleted()
    {
        if (++_measured == measuredCount)
            _cpu = _start!.Value.Finish();
    }

    internal Call Begin(int id, string method, SharpLinkCallContextValue context)
    {
        lock (_gate)
        {
            if (_stopping)
            {
                _late++;
                throw new InvalidDataException("RPC started during probe shutdown.");
            }
            if (!_started.Add(id))
            {
                _duplicates++;
                throw new InvalidDataException($"Duplicate operation {id}.");
            }
            var call = new Call(this, id, method,
                context.SessionId ?? throw new InvalidDataException("Missing server session."));
            if (id >= 0)
                _start ??= ProbeCpu.Start();
            _active++;
            return call;
        }
    }

    internal async Task<Report> StopAsync(ISharpLinkServer server, CancellationToken token)
    {
        int activeAtStop;
        lock (_gate)
        {
            _stopping = true;
            activeAtStop = _active;
            // Legacy servers without a requested count learn the run is over at EOF.
            if (measuredCount is null && _start is { } start)
                _cpu = start.Finish();
        }
        // StopAsync may return successfully after forcing outstanding calls to cancel.
        // Observe that counter only after measurement, through terminal cleanup.
        long forced = 0;
        var subscribed = false;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name == "sharplink.server.stop.unfinished_calls")
            {
                meter.EnableMeasurementEvents(instrument);
                subscribed = true;
            }
        };
        listener.SetMeasurementEventCallback<long>((_, count, _, _) => Interlocked.Add(ref forced, count));
        listener.Start();
        await server.StopAsync(TimeSpan.FromSeconds(10), token);
        await server.WaitForShutdownAsync(token);
        if (!subscribed)
            throw new InvalidDataException("Missing unfinished-call counter.");
        lock (_gate)
            return new Report(_started.Count, _duplicates, _late, activeAtStop, _active,
                _started.Count - _completed.Count, Interlocked.Read(ref forced), _completed.ToArray(), _cpu);
    }
}
