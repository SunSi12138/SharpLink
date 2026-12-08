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
    private const int Injection = 512;
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        bool scheduled = args.Length == 9 && args[7] is "scheduled" or "scheduled-verify";
        bool verify = (args.Length == 8 && args[7] == "verify-only") || (scheduled && args[7] == "scheduled-verify");
        int measuredWindows = 1;
        if ((!verify && !scheduled && args.Length != 7) ||
            (scheduled && (!int.TryParse(args[8], out measuredWindows) || measuredWindows is < 1 or > 8)) ||
            args[0] is not ("server" or "client" or "server-group") ||
            args[1] != Shape.Immediate ||
            !int.TryParse(args[5], out var groups) || groups is < 1 or > 5120 ||
            !int.TryParse(args[6], out var periodMicroseconds) ||
            periodMicroseconds is < 4000 or > 32000 ||
            (long)groups * periodMicroseconds > 138_000_000)
            throw new ArgumentException("server|client first-success-or-5ms-backoff output event-prefix affinity groups period-us");
        var shape = new Shape(args[1]);
        var output = args[2];
        try
        {
            Directory.CreateDirectory(output);
            using var process = Process.GetCurrentProcess();
            var mask = unchecked((ulong)process.ProcessorAffinity.ToInt64());
            if (mask != ulong.Parse(args[4], CultureInfo.InvariantCulture) || Environment.ProcessorCount < 2)
                throw new InvalidOperationException($"Peer affinity or runtime processor count: {mask:X8}, {Environment.ProcessorCount}.");
            var windows = verify
                ? Enumerable.Repeat(new Slot("verify", groups, true, false, false),
                    scheduled ? measuredWindows + 1 : 1).ToArray()
                : WindowPlan(groups, latency: true, measuredWindows);
            if (args[0] is "server" or "server-group")
            {
                var board = args[0] == "server-group"
                    ? JsonSerializer.Deserialize<ServerBoard>(File.ReadAllText(Path.Combine(output, "board.json")))!
                    : new ServerBoard([new LaneSettings(output, args[3])], new int[windows.Length]);
                if ((args[0] == "server-group" && (!scheduled || board.Lanes.Length is < 2 or > 4)) ||
                    board.Order.Length != board.Lanes.Length * windows.Length ||
                    board.Order.Any(lane => (uint)lane >= board.Lanes.Length) ||
                    board.Order.GroupBy(lane => lane).Count() != board.Lanes.Length ||
                    board.Order.GroupBy(lane => lane).Any(turns => turns.Count() != windows.Length) ||
                    board.Lanes.Select(l => l.Output).Distinct(StringComparer.OrdinalIgnoreCase).Count() != board.Lanes.Length ||
                    board.Lanes.Select(l => l.Prefix).Distinct(StringComparer.Ordinal).Count() != board.Lanes.Length)
                    throw new InvalidOperationException("Invalid shared listener schedule.");
                await ServerAsync(shape, board, windows, process, mask, scheduled).ConfigureAwait(false);
            }
            else
            {
                using var events = new PeerEvents(args[3], create: false);
                await ClientAsync(shape, output, windows, events, process, mask, periodMicroseconds, scheduled).ConfigureAwait(false);
            }
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(output, args[0] + ".error.txt"), e.ToString());
            return 1;
        }
    }

    private static Slot[] WindowPlan(int groups, bool latency, int measuredWindows) =>
        [new("warmup", 128, true, false, false),
         ..Enumerable.Repeat(new Slot("measured", groups, true, false, latency), measuredWindows)];

    private sealed record LaneSettings(string Output, string Prefix);
    private sealed record ServerBoard(LaneSettings[] Lanes, int[] Order);
    private sealed record ServerLane(string Output, PeerEvents Events, object Meta, Func<Drain> Capture,
        List<object> Receipts, RpcSession Session);

    private static async Task ServerAsync(
        Shape s, ServerBoard board, Slot[] slots, Process p, ulong mask, bool scheduled)
    {
        var baseline = new RpcAllocationBaselineService(Shape.C, s.PendingHandler);
        var service = new LocalModesService(s);
        var interceptor = s.ServerInterception ? new ServerInterceptor(s.ServerCallback) : null;
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        if (s.ConfiguredImmediate)
            builder.UseAdmissionControl(static options =>
            {
                options.MaxQueuedCalls = 0;
                options.MaxQueuedBytes = 0;
                options.Global.UseConcurrency(64);
            });
        builder.ReplaceService<IRpcAllocationBaseline>(baseline);
        builder.ReplaceService<ILocalModes>(service);
        if (interceptor is not null) builder.AddInterceptor(interceptor);
        if (s.CreditProfile)
            builder.UseRuntime(options => { options.FlowControl.StreamReceiveWindowBytes = s.CreditTight ? 1024 : 1_048_576; });
        var bound = (IPEndPoint)builder.Transport!.LocalEndPoint!;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync().ConfigureAwait(false);
        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        using var meter = new LocalMeter(s);
        using var trace = new TraceWitness(s, server: true);
        var laneEvents = new List<PeerEvents>(board.Lanes.Length);
        var lanes = new List<ServerLane>(board.Lanes.Length);
        try
        {
            // One listener and registry; the board admits only its next predeclared lane.
            foreach (var config in board.Lanes)
                laneEvents.Add(new PeerEvents(config.Prefix, create: true));
            foreach (var config in board.Lanes)
            {
                var path = config.Output;
                Directory.CreateDirectory(path);
                var portTemp = Path.Combine(path, "port.tmp");
                File.WriteAllText(portTemp, bound.Port.ToString(CultureInfo.InvariantCulture));
                File.Move(portTemp, Path.Combine(path, "port.txt"));
            }
            var physicalSessions = new HashSet<Guid>();
            for (int index = 0; index < board.Lanes.Length; index++)
            {
                var config = board.Lanes[index];
                var events = laneEvents[index];
                events.Wait("attached");
                var physical = Guid.Parse(File.ReadAllText(Path.Combine(config.Output, "physical-session.txt")));
                if (physical == Guid.Empty || !physicalSessions.Add(physical))
                    throw new InvalidOperationException("Two lanes did not get distinct physical sessions.");
                var conn = registry.SnapshotActive().Single(connection => connection.NStudyPhysicalIdentity == physical);
                var session = conn.Session;
                Drain Capture() => new(registry.TryGetValue(session.Id, out var current) && ReferenceEquals(current, conn) &&
                    conn.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls,
                    server.ActiveCallCountForDiagnostics, conn.ActiveCalls, server.PendingCallAdmissionsForDiagnostics,
                    conn.CallCancellations.Count, conn.NStudyBindings.Snapshot().Users, session.StreamManager.ActiveStreamCount,
                    service.Active, interceptor?.Capture().Active ?? 0, session.QueuedSendBytes, session.HasPendingSendPumpIdleWait,
                    session.PreCreditSerializedBytes, session.PreCreditSerializedWaiterCount);
                var meta = Metadata(s, p, mask, session, physical, meter);
                lanes.Add(new(config.Output, events, meta, Capture, new List<object>(slots.Length), session));
            }
            foreach (var laneIndex in board.Order)
            {
                var lane = lanes[laneIndex];
                var events = lane.Events;
                var capture = lane.Capture;
                var receipts = lane.Receipts;
                var w = slots[receipts.Count];
                var initial = WaitDrain(capture);
                foreach (var parked in lanes)
                    if (!ReferenceEquals(parked, lane) && !parked.Capture().Empty)
                        throw new InvalidOperationException("An unselected lane was not physically parked.");
                events.Send("ready");
                events.Wait("start");
                bool measured = w.Kind != "verify";
                var cpu = measured ? Cpu(p) : default;
                var handlersStart = baseline.GetCounts();
                var serviceStart = service.Capture();
                var tapsStart = interceptor?.Capture() ?? default;
                var traceStart = trace.Capture();
                var wireStart = trace.WireBytes;
                var metricStart = meter.Capture();
                var time = measured ? Stopwatch.GetTimestamp() : 0;
                var before = measured ? Alloc() : 0;
                events.Send("ack");
                var credit = s.CreditProfile ? events.WaitForCreditAndLogical(lane.Session) : default;
                if (!s.CreditProfile) events.Wait("logical");
                var logical = measured ? Alloc() : 0;
                if (w.Inject) Inject(w.Count * s.CallsPerBatch);
                var final = WaitDrain(capture);
                var end = measured ? Alloc() : 0;
                var stop = measured ? Stopwatch.GetTimestamp() : 0;
                var cpuEnd = measured ? Cpu(p) : default;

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
                var n = w.Rpc ? w.Count * s.CallsPerBatch : 0;
                var expected = n * (s.FailuresPerCall + 1);
                var usesPlain = UsesPlain(s);
                var hc = usesPlain ? n : 0;
                var pending = s.PendingHandler ? hc : 0;
                var svcCalls = usesPlain ? 0 : expected;
                var valid = h.Calls == hc && h.Registered == pending && h.Published == pending && h.Consumed == pending &&
                    svc.Calls == svcCalls && svc.FailedFirst == n * s.FailuresPerCall &&
                    svc.Cancelled == (s.HasFailure ? n : 0) &&
                    svc.Items == n * s.ItemCount && svc.Unexpected == 0 &&
                    inter.Entered == (s.ServerInterception ? expected : 0) &&
                    inter.Pending == (s.ServerCallback ? expected : 0) && inter.Resumed == inter.Pending &&
                    activities.Started == (s.IsActivity || s.IsOtel || s.IsOtlp ? n : 0) && activities.Stopped == activities.Started &&
                    activities.Exported == (s.IsOtel || s.IsOtlp ? n : 0) && activities.Tagged == activities.Stopped &&
                    (s.IsOtlp && n > 0 ? activities.ExportWireBytes > 0 : activities.ExportWireBytes == 0) &&
                    (s.CreditTight && n > 0 ? credit.PeakHeldBytes > 0 : credit.PeakHeldBytes == 0) &&
                    ms.Matches(s.IsMeter ? expected : 0, 0);
                receipts.Add(new { w.Kind, Expected = n, Valid = valid && ValidRaw(w, s.CallsPerBatch, before, logical, end, initial, final),
                    Raw = measured ? Raw(time, stop, cpu, cpuEnd, before, logical, end, initial, final) : null,
                    Handler = counts, Service = svc, Interceptor = inter, Activity = activities, Meter = ms, Credit = credit });
                if (scheduled)
                    Save(lane.Output, $"server-{receipts.Count - 1}.json", new { lane.Meta, Windows = new[] { receipts[^1] } });
                events.Send("drained");
            }
            // Keep every original session attached until all measured turns finish.
            foreach (var lane in lanes)
            {
                Save(lane.Output, "server.json", new { lane.Meta, Windows = lane.Receipts });
                lane.Events.Send("saved");
            }
            foreach (var lane in lanes)
                lane.Events.Wait("close");
        }
        catch
        {
            foreach (var lane in lanes)
                Save(lane.Output, "server.partial.json", new { lane.Meta, Windows = lane.Receipts });
            throw;
        }
        finally
        {
            foreach (var events in laneEvents)
                events.Dispose();
        }
    }

    private static async Task ClientAsync(
        Shape s, string path, Slot[] slots, PeerEvents events, Process p, ulong mask, int periodMicroseconds, bool scheduled)
    {
        var interceptor = s.ClientInterception ? new ClientInterceptor(s.ClientSource) : null;
        var retry = s.IsCustom ? new RetryPolicy(s.Delay, s.FailuresPerCall) : null;
        var clock = slots[0].Kind == "verify" && s.IsRetry ? new BackoffClock(s.Delay) : null;
        var admit = s.HasAdmission ? new AdmissionPolicy() : null;
        var port = int.Parse(File.ReadAllText(Path.Combine(path, "port.txt")), CultureInfo.InvariantCulture);
        var builder = SharpClientBuilder.Create().UseHeartbeat(TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        if (s.NamedEndpoint)
            builder.UseEndpoint(new SharpLinkEndpoint { Id = "local-benchmark",
                Address = new SharpLinkTcpAddress("127.0.0.1", port) }, SharpLinkTransportFactories.Sockets());
        else builder.UseTcp("127.0.0.1", port);
        if (s.CreditProfile)
            builder.UseRuntime(options => { options.FlowControl.StreamReceiveWindowBytes = s.CreditTight ? 1024 : 1_048_576; });
        if (s.Timed) builder.UseRequestTimeout(TimeSpan.FromSeconds(10)); else builder.DisableRequestTimeout();
        if (clock is not null) builder.UseTimeProvider(clock);
        if (interceptor is not null) builder.AddInterceptor(interceptor);
        if (s.IsBuiltIn || s.IsCustom)
            builder.UseRetry(o => { o.MaxAttempts = s.MaxAttempts; o.InitialBackoff = o.MaxBackoff = s.Delay; o.JitterRatio = 0; });
        if (retry is not null) builder.UseRetry(retry);
        if (admit is not null) builder.UseEndpointAdmission(admit);
        await using var client = (SharpLinkClient)builder.Build();
        var generation = client.GetRetryPolicySnapshot();
        if (generation.Kind != SharpLinkRetryPolicyKind.Disabled)
            throw new InvalidOperationException("The configured-immediate control must not enable Retry.");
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
        var witness = slots[0].Kind == "verify"
            ? await WitnessLogicalObserverAsync(modes!).ConfigureAwait(false) : 0;
        using var cadence = new NarrowCadence(periodMicroseconds);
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
        var meta = Metadata(s, p, mask, session, peer.PhysicalSessionId, meter, clock is not null, witness);
        var receipts = new List<object>(slots.Length);
        File.WriteAllText(Path.Combine(path, "physical-session.txt"), peer.PhysicalSessionId.ToString("D"));
        events.Send("attached");
        try
        {
            foreach (var w in slots)
            {
                if (scheduled) events.Wait("schedule");
                events.Wait("ready");
                var initial = WaitDrain(capture);
                var tapsStart = interceptor?.Capture() ?? default;
                var customStart = retry?.Capture() ?? default;
                var admissionStart = admit?.Capture() ?? default;
                var timerStart = clock?.Capture() ?? default;
                var traceStart = trace.Capture();
                var wireStart = trace.WireBytes;
                var metricStart = meter.Capture();
                bool measured = w.Kind != "verify";
                var cpu = measured ? Cpu(p) : default;
                var before = measured ? Alloc() : 0;
                events.Send("start");
                events.Wait("ack");
                var time = measured ? Stopwatch.GetTimestamp() : 0;
                var pace = measured ? cadence.Run(workers, w.Count, s.CallsPerWorkerPerBatch, w.Latency) : default;
                var work = measured ? pace.Work : workers.Run(w.Count * s.CallsPerWorkerPerBatch, w.Rpc, w.Latency);
                var logical = measured ? Alloc() : 0;
                var logicalStop = measured ? Stopwatch.GetTimestamp() : 0;
                events.Send("logical");
                if (w.Inject) Inject(w.Count * s.CallsPerBatch);
                var final = WaitDrain(capture);
                events.Wait("drained");
                final = final.Empty ? WaitDrain(capture) : final;
                var end = measured ? Alloc() : 0;
                var stop = measured ? Stopwatch.GetTimestamp() : 0;
                var cpuEnd = measured ? Cpu(p) : default;

                var taps = interceptor?.Capture() ?? default;
                var custom = retry?.Capture() ?? default;
                var ad = admit?.Capture() ?? default;
                var timer = clock?.Capture() ?? default;
                var timers = new { Armed = timer.Armed - timerStart.Armed, Fired = timer.Fired - timerStart.Fired };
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
                var n = w.Rpc ? w.Count * s.CallsPerBatch : 0;
                var calc = n * (s.FailuresPerCall + 1);
                var failures = n * s.FailuresPerCall;
                var valid = work.Error is null && work.Completed == w.Count * s.CallsPerBatch &&
                    work.Success == (s.HasFailure ? 0 : n) && work.Deadline == (s.IsExpiry ? n : 0) &&
                    work.CallerCancel == (s.IsCancel ? n : 0) && work.Items == n * s.ItemCount &&
                    inter.Entered == (s.ClientInterception ? n : 0) && inter.Resumed == (s.ClientSource ? n : 0) &&
                    (!s.ClientSource || n == 0 || inter.Pending > 0) &&
                    policy.Calls == (s.IsCustom ? failures : 0) && policy.Bad == 0 &&
                    admission.Acquired == (s.HasAdmission ? calc : 0) && admission.Reported == admission.Acquired &&
                    admission.RemoteFailed == (s.HasAdmission ? failures : 0) && admission.Bad == 0 &&
                    (clock is null || (timers.Armed == failures && timers.Fired == failures)) &&
                    activities.Started == (s.IsActivity || s.IsOtel || s.IsOtlp ? n : 0) && activities.Stopped == activities.Started &&
                    activities.Exported == (s.IsOtel || s.IsOtlp ? n : 0) && activities.Tagged == activities.Stopped &&
                    (s.IsOtlp && n > 0 ? activities.ExportWireBytes > 0 : activities.ExportWireBytes == 0) &&
                    ms.Matches(s.IsMeter ? n : 0, s.IsMeter ? calc : 0);
                LatencyHistogram.Summary? latency = null;
                if (valid && w.Latency)
                {
                    var bins = workers.Histogram();
                    latency = LatencyHistogram.Summarize(bins, n);
                    var name = scheduled ? $"latency-{receipts.Count}.histogram.bin" : "latency.histogram.bin";
                    using var histogram = new BinaryWriter(File.Create(Path.Combine(path, name)));
                    foreach (var count in bins) histogram.Write(count);
                }
                receipts.Add(new { w.Kind, Expected = n, Valid = valid && ValidRaw(w, s.CallsPerBatch, before, logical, end, initial, final),
                    Raw = measured ? Raw(time, stop, cpu, cpuEnd, before, logical, end, initial, final) : null,
                    LogicalTicks = measured ? logicalStop - time : 0, Audit = measured ? (NarrowCadence.Summary?)pace.Audit : null,
                    work.Completed, work.Success, work.Deadline, work.CallerCancel, work.ClientPending,
                    work.Items, Error = work.Error?.ToString(), Interceptor = inter, Policy = policy, Admission = admission,
                    Activity = activities, Meter = ms, Timers = timers, Latency = latency });
                if (scheduled)
                {
                    Save(path, $"client-{receipts.Count - 1}.json", new { Meta = meta, Windows = new[] { receipts[^1] } });
                    events.Send("complete");
                }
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

    private static object Metadata(Shape s, Process p, ulong mask, RpcSession session, Guid physical, LocalMeter meter,
        bool countingClock = false, int relayWitness = 0) =>
        new { Mode = s.Name, Pid = p.Id, Mask = mask, Processors = Environment.ProcessorCount, Concurrency = Shape.C,
            s.CallsPerBatch, s.Timed, s.WarmCallerToken, s.FailuresPerCall, CountingClock = countingClock,
            Stopwatch.Frequency,
            Framework = RuntimeInformation.FrameworkDescription, Runtime = Environment.Version.ToString(),
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(), OS = RuntimeInformation.OSDescription,
            ServerGC = GCSettings.IsServerGC, Tiering = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            ExecutablePath = Environment.ProcessPath,
            Observer = ObserverKind(), s.ConfiguredImmediate, RelayWitness = relayWitness,
            Transport = "TCP loopback", RuntimeProfile = session.RuntimeContext.PerformanceProfile.ToString(),
            NamedEndpoint = s.NamedEndpoint, LocalEndPoint = session.LocalEndPoint?.ToString(),
            RemoteEndPoint = session.RemoteEndPoint?.ToString(), PhysicalSession = physical, session.Id,
            Protocol = session.NegotiatedOptions?.ProtocolMinorVersion, Capabilities = session.NegotiatedCapabilities.ToString(),
            session.NegotiatedMaxFramePayloadBytes, session.NegotiatedOptions?.StreamReceiveWindowBytes,
            session.NegotiatedOptions?.ConnectionReceiveWindowBytes, MeterInstruments = meter.InstrumentCount };

    private static async Task<int> WitnessLogicalObserverAsync(ILocalModes service)
    {
        // Functional lanes only. The timed worker does not inspect result objects.
        var backing = typeof(ValueTask<int>).GetField("_obj", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var count = 0;
        var pending = new ValueTask<int>[Shape.C];
        for (int wave = 0; wave < 3; wave++)
        {
            for (int i = 0; i < pending.Length; i++)
            {
                pending[i] = service.RegularAsync(i, 50);
                if (backing.GetValue(pending[i])?.GetType().Name.StartsWith("ConcurrentUnaryLogicalCompletion", StringComparison.Ordinal) == true)
                    count++;
            }
            for (int i = 0; i < pending.Length; i++)
                if (await pending[i].ConfigureAwait(false) != i + 50)
                    throw new InvalidOperationException("Functional relay returned the wrong physical result.");
        }
        return count;
    }

    private static string ObserverKind()
    {
        var relay = typeof(SharpLinkClient).GetNestedType("ConcurrentUnaryLogicalCompletion`1", BindingFlags.NonPublic);
        return relay is null ? "stock" :
            typeof(IThreadPoolWorkItem).IsAssignableFrom(relay) ? "direct-queue" : "pooled-delegate";
    }

    private static void Save(string path, string file, object value) =>
        File.WriteAllText(Path.Combine(path, file), JsonSerializer.Serialize(value, s_json));
    // Measure each peer through physical drain; both versions use the same boundary snapshots.
    private static long Alloc() => GC.GetTotalAllocatedBytes(precise: true);
    private readonly record struct CpuCounters(long User, long Kernel, ulong Cycles);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint handle, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryProcessCycleTime(nint handle, out ulong cycles);

    private static CpuCounters Cpu(Process p)
    {
        if (!GetProcessTimes(p.Handle, out _, out _, out var kernel, out var user) ||
            !QueryProcessCycleTime(p.Handle, out var cycles))
            throw new InvalidOperationException($"Cannot read process CPU/cycles: {Marshal.GetLastWin32Error()}.");
        return new(user, kernel, cycles);
    }
    private static void Inject(int n) { for (var i = 0; i < n; i++) Workers.Inject(Injection); }
    private static object Raw(long start, long stop, CpuCounters cpu, CpuCounters cpuEnd, long before, long logical, long end,
        Drain initial, Drain final) => new { StartAllocated = before, LogicalAllocated = logical, DrainedAllocated = end,
        Bytes = end - before, LogicalBytes = logical - before, TailBytes = end - logical,
        WallTicks = stop - start,
        UserCpuTicks = cpuEnd.User - cpu.User, KernelCpuTicks = cpuEnd.Kernel - cpu.Kernel,
        CpuTicks = cpuEnd.User - cpu.User + cpuEnd.Kernel - cpu.Kernel, Cycles = cpuEnd.Cycles - cpu.Cycles,
        Initial = initial, Final = final };
    private static bool ValidRaw(Slot w, int callsPerBatch, long start, long logical, long end, Drain initial, Drain final) =>
        start <= logical && logical <= end && initial.Empty && final.Empty &&
        (!w.Inject || end - logical >= (long)w.Count * callsPerBatch * Injection);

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
            foreach (var name in new[] { "attached", "ready", "start", "ack", "logical", "drained", "saved", "close",
                "schedule", "complete" })
                _items.Add(name, create ? new EventWaitHandle(false, EventResetMode.AutoReset, prefix + name) :
                    EventWaitHandle.OpenExisting(prefix + name));
        }
        internal void Send(string name) { if (!_items[name].Set()) throw new InvalidOperationException(name); }
        internal void Wait(string name)
        {
            // A parked lane may wait through four other 44-second slots.
            if (!_items[name].WaitOne(TimeSpan.FromSeconds(330))) throw new TimeoutException(name);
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
