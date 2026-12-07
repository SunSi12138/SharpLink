using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Server;

[assembly: SupportedOSPlatform("windows")]

namespace SharpLink.Benchmarks;

internal static class Program
{
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 7 || args[0] is not ("server" or "client") || args[1] != "retry-custom-immediate-named-admit")
            throw new ArgumentException("server|client mode output event-prefix expected-affinity calibrate|formal target-rpc/s");
        var isServer = args[0] == "server";
        var shape = new Shape(args[1]);
        var output = args[2];
        try
        {
            Directory.CreateDirectory(output);
            using var process = Process.GetCurrentProcess();
            var mask = unchecked((ulong)process.ProcessorAffinity.ToInt64());
            if (mask != ulong.Parse(args[4], CultureInfo.InvariantCulture) || Environment.ProcessorCount < 2)
                throw new InvalidOperationException($"Peer affinity or runtime processor count: {mask:X8}, {Environment.ProcessorCount}.");
            using var events = new PeerEvents(args[3], isServer);
            var windows = WindowPlan(args[5]);
            var target = int.Parse(args[6], CultureInfo.InvariantCulture);
            if (target is not (3200 or 2400 or 1600)) throw new ArgumentOutOfRangeException(nameof(target));
            if (isServer) await ServerAsync(shape, output, windows, events, process, mask).ConfigureAwait(false);
            else await ClientAsync(shape, output, windows, events, process, mask, target).ConfigureAwait(false);
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(output, args[0] + ".error.txt"), e.ToString());
            return 1;
        }
    }

    // Counts are per worker; CPU and tails use the very same windows.
    private static Slot[] WindowPlan(string phase) => phase switch
    {
        "calibrate" => [new("warmup", 1024, true, false, false),
                        new("stock-1", 4096, true, false, true), new("stock-2", 4096, true, false, true)],
        "formal" => [new("warmup", 1024, true, false, false), new("measured", 16384, true, false, true)],
        _ => throw new ArgumentException("Unknown phase.", nameof(phase))
    };

    private static async Task ServerAsync(Shape s, string path, Slot[] slots, PeerEvents events, Process p, ulong mask)
    {
        var baseline = new RpcAllocationBaselineService(Shape.C, s.PendingHandler);
        var service = new LocalModesService(s);
        var interceptor = s.ServerInterception ? new ServerInterceptor(s.ServerCallback) : null;
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        builder.ReplaceService<IRpcAllocationBaseline>(baseline);
        builder.ReplaceService<ILocalModes>(service);
        if (interceptor is not null) builder.AddInterceptor(interceptor);
        if (s.CreditProfile)
            builder.UseRuntime(options => { options.FlowControl.StreamReceiveWindowBytes = s.CreditTight ? 1024 : 1_048_576; });
        var bound = (IPEndPoint)builder.Transport!.LocalEndPoint!;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync().ConfigureAwait(false);
        var portTemp = Path.Combine(path, "port.tmp");
        File.WriteAllText(portTemp, bound.Port.ToString(CultureInfo.InvariantCulture));
        File.Move(portTemp, Path.Combine(path, "port.txt"));
        events.Wait("attached");
        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        var conn = registry.SnapshotActive().Single();
        var session = conn.Session;
        using var meter = new LocalMeter(s);
        using var trace = new TraceWitness(s, server: true);
        var receipts = new List<object>(slots.Length);
        Drain DrainServer()
        {
            return new(registry.TryGetValue(session.Id, out var current) && ReferenceEquals(current, conn) &&
                conn.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls,
                server.ActiveCallCountForDiagnostics, conn.ActiveCalls, server.PendingCallAdmissionsForDiagnostics,
                conn.CallCancellations.Count, conn.NStudyBindings.Snapshot().Users, session.StreamManager.ActiveStreamCount,
                service.Active, interceptor?.Capture().Active ?? 0, session.QueuedSendBytes, session.HasPendingSendPumpIdleWait,
                session.PreCreditSerializedBytes, session.PreCreditSerializedWaiterCount);
        }
        var capture = (Func<Drain>)DrainServer;
        var meta = Metadata(s, p, mask, session, conn.NStudyPhysicalIdentity, meter);
        try
        {
            foreach (var w in slots)
            {
                var initial = WaitDrain(capture);
                events.Send("ready");
                events.Wait("start");
                var cpu = Cpu(p);
                var handlersStart = baseline.GetCounts();
                var serviceStart = service.Capture();
                var tapsStart = interceptor?.Capture() ?? default;
                var traceStart = trace.Capture();
                var wireStart = trace.WireBytes;
                var metricStart = meter.Capture();
                var time = Stopwatch.GetTimestamp();
                events.Send("ack");
                var credit = s.CreditProfile ? events.WaitForCreditAndLogical(session) : default;
                if (!s.CreditProfile) events.Wait("logical");
                var final = WaitDrain(capture);
                var stop = Stopwatch.GetTimestamp();
                var cpuEnd = Cpu(p);

                var h = baseline.GetCounts().Since(handlersStart);
                var svc = service.Capture().Since(serviceStart);
                var taps = interceptor?.Capture() ?? default;
                var tr = trace.Capture();
                var counts = new { h.Calls, h.Registered, h.Published, h.Consumed };
                var inter = new { Entered = taps.Entered - tapsStart.Entered, Pending = taps.Pending - tapsStart.Pending,
                    Resumed = taps.Resumed - tapsStart.Resumed };
                var activities = new { Started = tr.Started - traceStart.Started, Stopped = tr.Stopped - traceStart.Stopped,
                    Exported = tr.Exported - traceStart.Exported, Tagged = tr.Tagged - traceStart.Tagged,
                    ExportWireBytes = trace.WireBytes - wireStart };
                var ms = meter.Capture().Since(metricStart);
                var n = w.Rpc ? w.Count * Shape.C : 0;
                var expected = s.FailFirst ? 2 * n : n;
                var usesPlain = UsesPlain(s);
                var hc = usesPlain ? n : 0;
                var pending = s.PendingHandler ? hc : 0;
                var svcCalls = usesPlain ? 0 : expected;
                var valid = h.Calls == hc && h.Registered == pending && h.Published == pending && h.Consumed == pending &&
                    svc.Calls == svcCalls && svc.FailedFirst == (s.FailFirst ? n : 0) &&
                    svc.BackoffSeen == (s.Backoff ? n : 0) && svc.Cancelled == (s.HasFailure ? n : 0) &&
                    svc.Items == n * s.ItemCount && svc.Unexpected == 0 &&
                    inter.Entered == (s.ServerInterception ? expected : 0) &&
                    inter.Pending == (s.ServerCallback ? expected : 0) && inter.Resumed == inter.Pending &&
                    activities.Started == (s.IsActivity || s.IsOtel || s.IsOtlp ? n : 0) && activities.Stopped == activities.Started &&
                    activities.Exported == (s.IsOtel || s.IsOtlp ? n : 0) && activities.Tagged == activities.Stopped &&
                    (s.IsOtlp && n > 0 ? activities.ExportWireBytes > 0 : activities.ExportWireBytes == 0) &&
                    (s.CreditTight && n > 0 ? credit.PeakHeldBytes > 0 : credit.PeakHeldBytes == 0) &&
                    ms.Matches(s.IsMeter ? expected : 0, 0);
                receipts.Add(new { w.Kind, Expected = n, Valid = valid && initial.Empty && final.Empty,
                    Raw = Raw(time, stop, cpu, cpuEnd, initial, final),
                    Handler = counts, Service = svc, Interceptor = inter, Activity = activities, Meter = ms, Credit = credit });
                events.Send("drained");
            }
            Save(path, "server.json", new { Meta = meta, Windows = receipts });
            events.Send("saved");
            events.Wait("close");
        }
        catch
        {
            Save(path, "server.partial.json", new { Meta = meta, Windows = receipts });
            throw;
        }
    }

    private static async Task ClientAsync(Shape s, string path, Slot[] slots, PeerEvents events, Process p, ulong mask, int target)
    {
        var interceptor = s.ClientInterception ? new ClientInterceptor(s.ClientSource) : null;
        var retry = s.IsCustom ? new RetryPolicy(s.Delay) : null;
        var admit = s.HasAdmission ? new AdmissionPolicy() : null;
        var port = int.Parse(File.ReadAllText(Path.Combine(path, "port.txt")), CultureInfo.InvariantCulture);
        var builder = SharpClientBuilder.Create().UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        if (s.NamedEndpoint)
            builder.UseEndpoint(new SharpLinkEndpoint { Id = "local-benchmark",
                Address = new SharpLinkTcpAddress("127.0.0.1", port) }, SharpLinkTransportFactories.Sockets());
        else builder.UseTcp("127.0.0.1", port);
        if (s.CreditProfile)
            builder.UseRuntime(options => { options.FlowControl.StreamReceiveWindowBytes = s.CreditTight ? 1024 : 1_048_576; });
        if (s.Timed) builder.UseRequestTimeout(); else builder.DisableRequestTimeout();
        if (interceptor is not null) builder.AddInterceptor(interceptor);
        if (s.IsBuiltIn || s.IsCustom)
            builder.UseRetry(o => { o.MaxAttempts = 2; o.InitialBackoff = o.MaxBackoff = s.Delay; o.JitterRatio = 0; });
        if (retry is not null) builder.UseRetry(retry);
        if (admit is not null) builder.UseEndpointAdmission(admit);
        await using var client = (SharpLinkClient)builder.Build();
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAsync(setup.Token).ConfigureAwait(false);
        var usePlain = UsesPlain(s);
        var plain = usePlain ? await BenchmarkEnvironment.PrepareServiceAsync<IRpcAllocationBaseline>(client, setup.Token).ConfigureAwait(false) : null;
        var modes = !usePlain ? await BenchmarkEnvironment.PrepareServiceAsync<ILocalModes>(client, setup.Token).ConfigureAwait(false) : null;
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var conn) || selector.ObservedSession is not { } peer)
            throw new InvalidOperationException("prepared client Session was not observed");
        var session = conn.Session;
        using var meter = new LocalMeter(s);
        using var trace = new TraceWitness(s, server: false);
        await using var workers = new Workers(s, plain, modes);
        using var cadence = new FixedCadence(target);
        if (slots[^1].Latency) LatencyHistogram.ValidateLayout();
        Drain DrainClient()
        {
            var same = client.ReadyConnectionCount == 1 && selector.TryGetConnection(out var current) &&
                ReferenceEquals(current, conn) && conn.CanAcceptCalls;
            return new(same, ((ISharpLinkClientDrainInspector)client).ActiveCallCount, conn.ActiveCallCount,
                conn.CallAdmissionReservationCount, 0, 0, session.StreamManager.ActiveStreamCount, 0, 0,
                session.QueuedSendBytes, session.HasPendingSendPumpIdleWait,
                session.PreCreditSerializedBytes, session.PreCreditSerializedWaiterCount);
        }
        var capture = (Func<Drain>)DrainClient;
        var meta = Metadata(s, p, mask, session, peer.PhysicalSessionId, meter);
        var receipts = new List<object>(slots.Length);
        events.Send("attached");
        try
        {
            foreach (var w in slots)
            {
                events.Wait("ready");
                var initial = WaitDrain(capture);
                var tapsStart = interceptor?.Capture() ?? default;
                var customStart = retry?.Capture() ?? default;
                var admissionStart = admit?.Capture() ?? default;
                var traceStart = trace.Capture();
                var wireStart = trace.WireBytes;
                var metricStart = meter.Capture();
                var cpu = Cpu(p);
                events.Send("start");
                events.Wait("ack");
                var time = Stopwatch.GetTimestamp();
                var paced = cadence.Run(workers, w.Count, w.Latency);
                var work = paced.Work;
                var logicalStop = Stopwatch.GetTimestamp();
                events.Send("logical");
                var final = WaitDrain(capture);
                events.Wait("drained");
                final = final.Empty ? WaitDrain(capture) : final;
                var stop = Stopwatch.GetTimestamp();
                var cpuEnd = Cpu(p);

                var taps = interceptor?.Capture() ?? default;
                var custom = retry?.Capture() ?? default;
                var ad = admit?.Capture() ?? default;
                var tr = trace.Capture();
                var inter = new { Entered = taps.Entered - tapsStart.Entered, Pending = taps.Pending - tapsStart.Pending,
                    Resumed = taps.Resumed - tapsStart.Resumed };
                var policy = new { Calls = custom.Calls - customStart.Calls, Bad = custom.Bad - customStart.Bad };
                var admission = new { Acquired = ad.Acquired - admissionStart.Acquired,
                    Reported = ad.Reported - admissionStart.Reported, RemoteFailed = ad.RemoteFailed - admissionStart.RemoteFailed,
                    Bad = ad.Bad - admissionStart.Bad };
                var activities = new { Started = tr.Started - traceStart.Started, Stopped = tr.Stopped - traceStart.Stopped,
                    Exported = tr.Exported - traceStart.Exported, Tagged = tr.Tagged - traceStart.Tagged,
                    ExportWireBytes = trace.WireBytes - wireStart };
                var ms = meter.Capture().Since(metricStart);
                var n = w.Rpc ? w.Count * Shape.C : 0;
                var calc = s.FailFirst ? n * 2 : n;
                var valid = work.Error is null && work.Completed == w.Count * Shape.C &&
                    work.Success == (s.HasFailure ? 0 : n) && work.Deadline == (s.IsExpiry ? n : 0) &&
                    work.CallerCancel == (s.IsCancel ? n : 0) && work.Items == n * s.ItemCount &&
                    inter.Entered == (s.ClientInterception ? n : 0) && inter.Resumed == (s.ClientSource ? n : 0) &&
                    (!s.ClientSource || n == 0 || inter.Pending > 0) &&
                    policy.Calls == (s.IsCustom && s.FailFirst ? n : 0) && policy.Bad == 0 &&
                    admission.Acquired == (s.HasAdmission ? calc : 0) && admission.Reported == admission.Acquired &&
                    admission.RemoteFailed == (s.HasAdmission && s.FailFirst ? n : 0) && admission.Bad == 0 &&
                    activities.Started == (s.IsActivity || s.IsOtel || s.IsOtlp ? n : 0) && activities.Stopped == activities.Started &&
                    activities.Exported == (s.IsOtel || s.IsOtlp ? n : 0) && activities.Tagged == activities.Stopped &&
                    (s.IsOtlp && n > 0 ? activities.ExportWireBytes > 0 : activities.ExportWireBytes == 0) &&
                    ms.Matches(s.IsMeter ? n : 0, s.IsMeter ? calc : 0);
                LatencyHistogram.Summary? latency = null;
                if (valid && w.Latency)
                {
                    var bins = workers.Histogram();
                    latency = LatencyHistogram.Summarize(bins, n);
                    using var histogram = new BinaryWriter(File.Create(Path.Combine(path, w.Kind + ".histogram.bin")));
                    foreach (var count in bins) histogram.Write(count);
                }
                receipts.Add(new { w.Kind, Expected = n, Valid = valid && initial.Empty && final.Empty,
                    Raw = Raw(time, stop, cpu, cpuEnd, initial, final),
                    Pacing = new { Target = cadence.TargetRpcPerSecond, paced.Releases, paced.Overruns, paced.MaxReleaseLagMs,
                        paced.IntervalTicks, paced.MinSpacingTicks, paced.ActualMinSpacingTicks, paced.RephaseDebtTicks, paced.Ledger },
                    LogicalTicks = logicalStop - time, work.Completed, work.Success, work.Deadline, work.CallerCancel, work.ClientPending,
                    work.Items, Error = work.Error?.ToString(), Interceptor = inter, Policy = policy, Admission = admission,
                    Activity = activities, Meter = ms, Latency = latency });
            }
            Save(path, "client.json", new { Meta = meta, Windows = receipts });
            events.Wait("saved");
            events.Send("close");
        }
        catch
        {
            Save(path, "client.partial.json", new { Meta = meta, Windows = receipts });
            events.Send("close");
            throw;
        }
    }

    private static bool UsesPlain(Shape s) => s.Plain || s.PendingHandler ||
        !s.IsRetry && (s.ClientInterception || s.ServerInterception);

    private static object Metadata(Shape s, Process p, ulong mask, RpcSession session, Guid physical, LocalMeter meter) =>
        new { Concurrency = Shape.C, Mode = s.Name, Pid = p.Id, Mask = mask, Processors = Environment.ProcessorCount, Stopwatch.Frequency,
            Framework = RuntimeInformation.FrameworkDescription, Runtime = Environment.Version.ToString(),
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(), OS = RuntimeInformation.OSDescription,
            ServerGC = GCSettings.IsServerGC, Tiering = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            Transport = "TCP loopback", RuntimeProfile = session.RuntimeContext.PerformanceProfile.ToString(),
            NamedEndpoint = s.NamedEndpoint, LocalEndPoint = session.LocalEndPoint?.ToString(),
            RemoteEndPoint = session.RemoteEndPoint?.ToString(), PhysicalSession = physical, session.Id,
            Protocol = session.NegotiatedOptions?.ProtocolMinorVersion, Capabilities = session.NegotiatedCapabilities.ToString(),
            session.NegotiatedMaxFramePayloadBytes, session.NegotiatedOptions?.StreamReceiveWindowBytes,
            session.NegotiatedOptions?.ConnectionReceiveWindowBytes, MeterInstruments = meter.InstrumentCount };

    private static void Save(string path, string file, object value) =>
        File.WriteAllText(Path.Combine(path, file), JsonSerializer.Serialize(value, s_json));
    private static long Cpu(Process p) { p.Refresh(); return p.TotalProcessorTime.Ticks; }
    private static object Raw(long start, long stop, long cpu, long cpuEnd, Drain initial, Drain final) =>
        new { WallTicks = stop - start, CpuTicks = cpuEnd - cpu, Initial = initial, Final = final };

    private static Drain WaitDrain(Func<Drain> capture)
    {
        var start = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (true)
        {
            var snap = capture();
            if (snap.Empty || !snap.SameSession || Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(7))
                return snap;
            spin.SpinOnce();
        }
    }

    private readonly record struct Slot(string Kind, int Count, bool Rpc, bool Inject, bool Latency);
    private readonly record struct CreditObservation(int PositiveSamples, long PeakHeldBytes, int PeakBudgetWaiters);
    private readonly record struct Drain(bool SameSession, int LogicalOrGlobal, int ConnectionCalls, int ReservationsOrAdmissions,
        int CallCancellations, int BindingUsers, int Streams, int ServiceActive, int CallbackActive,
        long SendBytes, bool SendIdle, long PreCreditBytes, int PreCreditWaiters)
    {
        public bool Empty => SameSession && LogicalOrGlobal == 0 && ConnectionCalls == 0 && ReservationsOrAdmissions == 0 &&
            CallCancellations == 0 && BindingUsers == 0 && Streams == 0 && ServiceActive == 0 && CallbackActive == 0 &&
            SendBytes == 0 && SendIdle && PreCreditBytes == 0 && PreCreditWaiters == 0;
    }

    private sealed class PeerEvents : IDisposable
    {
        private readonly Dictionary<string, EventWaitHandle> _items = new(StringComparer.Ordinal);
        internal PeerEvents(string prefix, bool create)
        {
            foreach (var name in new[] { "attached", "ready", "start", "ack", "logical", "drained", "saved", "close" })
                _items.Add(name, create ? new EventWaitHandle(false, EventResetMode.AutoReset, prefix + name) :
                    EventWaitHandle.OpenExisting(prefix + name));
        }
        internal void Send(string name) { if (!_items[name].Set()) throw new InvalidOperationException(name); }
        internal void Wait(string name)
        {
            if (!_items[name].WaitOne(TimeSpan.FromSeconds(180))) throw new TimeoutException(name);
        }
        internal CreditObservation WaitForCreditAndLogical(RpcSession session)
        {
            var logical = _items["logical"];
            var time = Stopwatch.GetTimestamp();
            int positive = 0, peakWaiters = 0;
            long peak = 0;
            do
            {
                var amount = session.PreCreditSerializedBytes;
                if (amount > 0) positive++;
                peak = Math.Max(peak, amount);
                peakWaiters = Math.Max(peakWaiters, session.PreCreditSerializedWaiterCount);
                if (Stopwatch.GetElapsedTime(time) >= TimeSpan.FromSeconds(75)) throw new TimeoutException("logical credit window");
            } while (!logical.WaitOne(1));
            return new(positive, peak, peakWaiters);
        }
        public void Dispose() { foreach (var e in _items.Values) e.Dispose(); }
    }

    // Retains M01's full instrument subscription and reference/tag checks for the
    // ordinary Meter control. The combination has a different generated method.
    private sealed class LocalMeter : IDisposable
    {
        private readonly RpcAllocationMeterWitness? _m01;
        private readonly MeterListener? _listener;
        private long _started, _completed, _attempts, _activeAdd, _activeSub, _duration, _bad;
        private int _count;
        internal LocalMeter(Shape s)
        {
            if (s.Name == "meter-only") { _m01 = new(true); return; }
            if (!s.IsMeter) return;
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (!ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter)) return;
                    _count++;
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                switch (instrument.Name)
                {
                    case "sharplink.calls.started": Interlocked.Add(ref _started, value); break;
                    case "sharplink.calls.completed": Interlocked.Add(ref _completed, value); break;
                    case "sharplink.calls.active" when value > 0: Interlocked.Add(ref _activeAdd, value); break;
                    case "sharplink.calls.active" when value < 0: Interlocked.Add(ref _activeSub, -value); break;
                    case "sharplink.client.attempts": Interlocked.Add(ref _attempts, value); break;
                    case "sharplink.calls.failed":
                    case "sharplink.calls.abandoned":
                    case "sharplink.client.retries": Interlocked.Add(ref _bad, value); break;
                }
            });
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                if (instrument.Name == "sharplink.calls.duration") Interlocked.Increment(ref _duration);
            });
            _listener.Start();
        }

        internal int InstrumentCount => _m01?.InstrumentCount ?? _count;
        internal MeterCounts Capture()
        {
            if (_m01 is not null)
            {
                var m = _m01.Capture();
                return new(m.Client.Started+m.Server.Started, m.Client.Completed+m.Server.Completed,
                    m.Client.ActiveAdded+m.Server.ActiveAdded, m.Client.ActiveRemoved+m.Server.ActiveRemoved,
                    m.Client.Duration+m.Server.Duration, m.Attempts, m.Unexpected + (_m01.IsValidMode() ? 0 : 1));
            }
            return new(Volatile.Read(ref _started), Volatile.Read(ref _completed), Volatile.Read(ref _activeAdd),
                Volatile.Read(ref _activeSub), Volatile.Read(ref _duration), Volatile.Read(ref _attempts), Volatile.Read(ref _bad));
        }
        public void Dispose() { _m01?.Dispose(); _listener?.Dispose(); }
    }
    private readonly record struct MeterCounts(long Started, long Completed, long ActiveAdds, long ActiveSubs, long Duration,
        long Attempts, long Bad)
    {
        internal MeterCounts Since(MeterCounts b) => new(Started-b.Started, Completed-b.Completed,
            ActiveAdds-b.ActiveAdds, ActiveSubs-b.ActiveSubs, Duration-b.Duration, Attempts-b.Attempts, Bad-b.Bad);
        internal bool Matches(int calls, int attempts) =>
            Started == calls && Completed == calls && ActiveAdds == calls && ActiveSubs == calls && Duration == calls &&
            Attempts == attempts && Bad == 0;
    }
}
