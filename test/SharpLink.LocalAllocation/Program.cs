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

internal static partial class Program
{
    private const int Injection = 512;
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--alloc-only", var profile])
            return await AllocOnlyAsync(profile).ConfigureAwait(false);
        if (args is ["--verify-spill"])
        {
            await VerifySpillAsync().ConfigureAwait(false);
            return 0;
        }
        if (args is ["--verify-batch"])
        {
            await VerifyBatchAsync().ConfigureAwait(false);
            return 0;
        }
        if (args.Length != 6 || args[0] is not ("server" or "client"))
            throw new ArgumentException("server|client mode output event-prefix unused hosted-role-diag");
        var isServer = args[0] == "server";
        var shape = new Shape(args[1]);
        var output = args[2];
        try
        {
            Directory.CreateDirectory(output);
            using var process = Process.GetCurrentProcess();
            var mask = unchecked((ulong)process.ProcessorAffinity.ToInt64());
            if (args[5] != "hosted-role-diag" ||
                Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
                throw new InvalidOperationException("Timed peer roles require the GitHub-hosted runner.");
            using var events = new PeerEvents(args[3], isServer);
            var windows = WindowPlan(shape.NaturalBatch);
            if (isServer) await ServerAsync(shape, output, windows, events, process, mask).ConfigureAwait(false);
            else await ClientAsync(shape, output, windows, events, process, mask).ConfigureAwait(false);
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(output, args[0] + ".error.txt"), e.ToString());
            return 1;
        }
    }

    private static Slot[] WindowPlan(bool natural) =>
        new[] {
            new Slot("cold", 1, true, false, false),
            new Slot("warmup", natural ? 512 : 256, true, false, false),
            new Slot("warm-control", 32, false, false, false),
            new Slot("warm-injection", 32, false, true, false),
            new Slot("control", 512, false, false, false),
            new Slot("injection", 128, false, true, false),
            new Slot("raw-1", natural ? 512 : 256, true, false, false),
            new Slot("raw-2", natural ? 512 : 256, true, false, false),
            new Slot("raw-3", natural ? 512 : 256, true, false, false),
            new Slot("raw-4", natural ? 512 : 256, true, false, false)
        };

    private static Func<long[]>? FindNativeAudit() =>
        typeof(RpcSession).Assembly.GetType("SharpLink.Runtime.NativeBatchAudit")
            ?.GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic)?.CreateDelegate<Func<long[]>>();

    private static Func<long[]>? FindPhysicalAudit() =>
        typeof(RpcSession).Assembly.GetType("SharpLink.Runtime.NativeBatchAudit")
            ?.GetMethod("CapturePhysicalFlushes", BindingFlags.Static | BindingFlags.NonPublic)?.CreateDelegate<Func<long[]>>();

    private static long[]? PhysicalAuditDelta(long[]? before, long[]? after)
    {
        if (before is null || after is null)
            return null;
        if (before.Length > after.Length)
            throw new InvalidOperationException("Physical flush witness regressed.");
        return after[before.Length..];
    }

    private static long[]? NativeAuditDelta(long[]? before, long[]? after)
    {
        if (before is null || after is null)
            return null;
        const int counters = 75;
        if (before.Length < counters || after.Length < before.Length)
            throw new InvalidOperationException("Native audit sequence is not monotonic.");
        var delta = new long[counters + after.Length - before.Length];
        for (var i = 0; i < counters; i++)
            delta[i] = after[i] - before[i];
        Array.Copy(after, before.Length, delta, counters, after.Length - before.Length);
        return delta;
    }

    private static async Task ServerAsync(Shape s, string path, Slot[] slots, PeerEvents events, Process p, ulong mask)
    {
        var baseline = new RpcAllocationBaselineService(s.Concurrency, s.PendingHandler);
        var service = new LocalModesService(s);
        var interceptor = s.ServerInterception ? new ServerInterceptor(s.ServerCallback) : null;
        var pipeName = s.SharedMemory ? $"slp{Guid.NewGuid():N}" : null;
        var builder = SharpLinkServerBuilder.Create()
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        if (pipeName is null) builder.UseTcp(0, IPAddress.Loopback);
        else builder.UseSharedMemory(pipeName, s.Spill ? ConfigureSpillRing : null);
        if (s.BatchWindow)
            // The one-byte threshold flushes every nonempty frame on the stock
            // server. Keep the public profile, transport and clock unchanged.
            builder.UseRpcSessionFlush(
                s.NaturalBatch ? 1 : RpcSessionFlushOptions.Default.FlushSizeThreshold, s.BatchMaxLatency);
        builder.ReplaceService<IRpcAllocationBaseline>(baseline);
        builder.ReplaceService<ILocalModes>(service);
        if (interceptor is not null) builder.AddInterceptor(interceptor);
        var readyFile = pipeName is null ? "port.txt" : "endpoint.txt";
        var address = pipeName ?? ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port.ToString(CultureInfo.InvariantCulture);
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync().ConfigureAwait(false);
        var readyTemp = Path.Combine(path, readyFile + ".tmp");
        File.WriteAllText(readyTemp, address);
        File.Move(readyTemp, Path.Combine(path, readyFile));
        events.Wait("attached");
        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        var conn = registry.SnapshotActive().Single();
        var session = conn.Session;
        var shmReader = GetSharedMemoryReader(s, session);
        var captureSpill = GetSpillCapture(s, session);
        using var meter = new LocalMeter(s);
        using var trace = new TraceWitness(s, server: true);
        var receipts = new List<object>(slots.Length);
        var nativeAudit = FindNativeAudit();
        var physicalAudit = s.NaturalBatch ? FindPhysicalAudit() ??
            throw new InvalidOperationException("Missing physical flush witness.") : null;
        Drain DrainServer()
        {
            return new(registry.TryGetValue(session.Id, out var current) && ReferenceEquals(current, conn) &&
                conn.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls,
                server.ActiveCallCountForDiagnostics, conn.ActiveCalls, server.PendingCallAdmissionsForDiagnostics,
                conn.CallCancellations.Count, conn.NStudyBindings.Snapshot().Users, session.StreamManager.ActiveStreamCount,
                service.Active, interceptor?.Capture().Active ?? 0, session.QueuedSendBytes, session.HasPendingSendPumpIdleWait,
                shmReader?.HasPendingDataWait);
        }
        var capture = (Func<Drain>)DrainServer;
        var serverPolicy = s.NaturalBatch ? server.GetRpcSessionFlushPolicySnapshot() : (SharpLinkRpcSessionFlushPolicySnapshot?)null;
        if (serverPolicy is { } observed &&
            (observed.FlushSizeThreshold != 1 || observed.MaxLatency != s.BatchMaxLatency))
            throw new InvalidOperationException("Stock server did not publish the immediate threshold.");
        var meta = Metadata(s, p, mask, session, conn.NStudyPhysicalIdentity, meter, pipeName, serverPolicy);
        try
        {
            foreach (var w in slots)
            {
                var initial = WaitDrain(capture);
                events.Send("ready");
                events.Wait("start");
                var auditBefore = nativeAudit?.Invoke();
                var physicalBefore = physicalAudit?.Invoke();
                var cpu = Cpu(p);
                var cycles = ProcessCycles(p);
                var handlersStart = baseline.GetCounts();
                var serviceStart = service.Capture();
                var tapsStart = interceptor?.Capture() ?? default;
                var traceStart = trace.Capture();
                var metricStart = meter.Capture();
                var spillStart = captureSpill?.Invoke() ?? default;
                var time = Stopwatch.GetTimestamp();
                var before = Alloc();
                events.Send("ack");
                events.Wait("logical");
                var logical = Alloc();
                if (w.Inject) Inject(w.Count * s.Concurrency);
                var final = WaitDrain(capture);
                var end = Alloc();
                var stop = Stopwatch.GetTimestamp();
                var cycleEnd = ProcessCycles(p);
                var cpuEnd = Cpu(p);
                var usedCycles = checked(cycleEnd - cycles);
                var timerCounts = NativeAuditDelta(auditBefore, nativeAudit?.Invoke());
                var physicalFlushes = PhysicalAuditDelta(physicalBefore, physicalAudit?.Invoke());

                var h = baseline.GetCounts().Since(handlersStart);
                var svc = service.Capture().Since(serviceStart);
                var taps = interceptor?.Capture() ?? default;
                var tr = trace.Capture();
                var counts = new { h.Calls, h.Registered, h.Published, h.Consumed };
                var inter = new { Entered = taps.Entered - tapsStart.Entered, Pending = taps.Pending - tapsStart.Pending,
                    Resumed = taps.Resumed - tapsStart.Resumed };
                var activities = new { Started = tr.Started - traceStart.Started, Stopped = tr.Stopped - traceStart.Stopped,
                    Exported = tr.Exported - traceStart.Exported, Tagged = tr.Tagged - traceStart.Tagged };
                var ms = meter.Capture().Since(metricStart);
                var spill = SpillSince(captureSpill, spillStart);
                var n = w.Rpc ? w.Count * s.Concurrency : 0;
                var expected = s.FailFirst ? 2 * n : n;
                var hc = s.Plain || s.PendingHandler || !s.IsRetry && (s.ClientInterception || s.ServerInterception) ? n : 0;
                var pending = s.PendingHandler ? hc : 0;
                var svcCalls = hc == n && (s.Plain || s.PendingHandler || !s.IsRetry && (s.ClientInterception || s.ServerInterception)) ? 0 : expected;
                var valid = h.Calls == hc && h.Registered == pending && h.Published == pending && h.Consumed == pending &&
                    svc.Calls == svcCalls && svc.FailedFirst == (s.FailFirst ? n : 0) &&
                    svc.BackoffSeen == (s.Backoff ? n : 0) && svc.Cancelled == (s.HasFailure ? n : 0) &&
                    svc.Items == n * s.ItemCount && svc.Unexpected == 0 &&
                    inter.Entered == (s.ServerInterception ? expected : 0) &&
                    inter.Pending == (s.ServerCallback ? expected : 0) && inter.Resumed == inter.Pending &&
                    activities.Started == (s.IsActivity || s.IsOtel ? n : 0) && activities.Stopped == activities.Started &&
                    activities.Exported == (s.IsOtel ? n : 0) && activities.Tagged == activities.Stopped &&
                    ms.Matches(s.IsMeter ? expected : 0, 0);
                receipts.Add(new { w.Kind, Expected = n, Valid = valid && ValidRaw(s, w, before, logical, end, initial, final),
                    Raw = Raw(time, stop, cpu, cpuEnd, before, logical, end, initial, final),
                    Handler = counts, Service = svc, Interceptor = inter, Activity = activities, Meter = ms,
                    Spill = spill, NativeTimerAudit = timerCounts, PhysicalFlushes = physicalFlushes, CpuCycles = usedCycles });
                File.WriteAllText(Path.Combine(path, "server.progress.txt"), w.Kind);
                events.Send("drained");
            }
            Save(path, "server.json", new { Meta = meta, Windows = receipts,
                SystemClock = ReferenceEquals(session.RuntimeContext.TimeProvider, TimeProvider.System),
                PositiveItem = HasPositiveItem(session) });
            events.Send("saved");
            events.Wait("close");
        }
        catch
        {
            Save(path, "server.partial.json", new { Meta = meta, Windows = receipts });
            throw;
        }
    }

    private static async Task ClientAsync(Shape s, string path, Slot[] slots, PeerEvents events, Process p, ulong mask)
    {
        var interceptor = s.ClientInterception ? new ClientInterceptor(s.ClientSource) : null;
        var retry = s.IsCustom ? new RetryPolicy(s.Delay) : null;
        var admit = s.HasAdmission ? new AdmissionPolicy() : null;
        var builder = SharpClientBuilder.Create()
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        string? pipeName = null;
        if (s.SharedMemory)
        {
            pipeName = File.ReadAllText(Path.Combine(path, "endpoint.txt"));
            builder.UseSharedMemory(pipeName, s.Spill ? ConfigureSpillRing : null);
        }
        else
        {
            var port = int.Parse(File.ReadAllText(Path.Combine(path, "port.txt")), CultureInfo.InvariantCulture);
            builder.UseTcp("127.0.0.1", port);
        }
        if (s.BatchWindow)
            builder.UseRpcSessionFlush(
                RpcSessionFlushOptions.Default.FlushSizeThreshold, s.BatchMaxLatency);
        if (s.Timed) builder.UseRequestTimeout(); else builder.DisableRequestTimeout();
        if (interceptor is not null) builder.AddInterceptor(interceptor);
        if (s.IsBuiltIn || s.IsCustom)
            builder.UseRetry(o => { o.MaxAttempts = 2; o.InitialBackoff = o.MaxBackoff = s.Delay; o.JitterRatio = 0; });
        if (retry is not null) builder.UseRetry(retry);
        if (admit is not null) builder.UseEndpointAdmission(admit);
        await using var client = (SharpLinkClient)builder.Build();
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAsync(setup.Token).ConfigureAwait(false);
        var usePlain = s.Plain || s.PendingHandler || s.ClientInterception && !s.IsRetry || s.ServerInterception && !s.IsRetry;
        var plain = usePlain ? await BenchmarkEnvironment.PrepareServiceAsync<IRpcAllocationBaseline>(client, setup.Token).ConfigureAwait(false) : null;
        var modes = !usePlain ? await BenchmarkEnvironment.PrepareServiceAsync<ILocalModes>(client, setup.Token).ConfigureAwait(false) : null;
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var conn) || selector.ObservedSession is not { } peer)
            throw new InvalidOperationException("prepared client Session was not observed");
        var session = conn.Session;
        var shmReader = GetSharedMemoryReader(s, session);
        var captureSpill = GetSpillCapture(s, session);
        using var meter = new LocalMeter(s);
        using var trace = new TraceWitness(s, server: false);
        using var writerWait = s.Spill ? new WriterWaitWitness() : null;
        await using var workers = new Workers(s, plain, modes);
        if (slots[^1].Latency) LatencyHistogram.ValidateLayout();
        Drain DrainClient()
        {
            var same = client.ReadyConnectionCount == 1 && selector.TryGetConnection(out var current) &&
                ReferenceEquals(current, conn) && conn.CanAcceptCalls;
            return new(same, ((ISharpLinkClientDrainInspector)client).ActiveCallCount, conn.ActiveCallCount,
                conn.CallAdmissionReservationCount, 0, 0, session.StreamManager.ActiveStreamCount, 0, 0,
                session.QueuedSendBytes, session.HasPendingSendPumpIdleWait,
                shmReader?.HasPendingDataWait);
        }
        var capture = (Func<Drain>)DrainClient;
        var offers = s.NaturalBatch ? new long[slots.Max(w => w.Count)] : null;
        void RecordNaturalOffer(int index)
        {
            // Each request is awaited before this callback next runs. Confirm that
            // our producer/send leases and reader are back at the physical boundary.
            var boundary = WaitDrain(capture);
            if (!boundary.Empty || boundary.SharedMemoryReadWait is not true)
                throw new InvalidOperationException("Previous client offer did not physically drain.");
            offers![index] = Stopwatch.GetTimestamp();
        }
        Action<int>? recordNaturalOffer = offers is null ? null : RecordNaturalOffer;
        var meta = Metadata(s, p, mask, session, peer.PhysicalSessionId, meter, pipeName);
        var receipts = new List<object>(slots.Length);
        var nativeAudit = FindNativeAudit();
        var physicalAudit = s.NaturalBatch ? FindPhysicalAudit() ??
            throw new InvalidOperationException("Missing physical flush witness.") : null;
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
                var metricStart = meter.Capture();
                var writerStart = writerWait?.Arms ?? 0;
                var spillStart = captureSpill?.Invoke() ?? default;
                var auditBefore = nativeAudit?.Invoke();
                var physicalBefore = physicalAudit?.Invoke();
                var cpu = Cpu(p);
                var cycles = ProcessCycles(p);
                var before = Alloc();
                events.Send("start");
                events.Wait("ack");
                var time = Stopwatch.GetTimestamp();
                var work = workers.Run(w.Count, w.Rpc, w.Latency, w.Rpc ? recordNaturalOffer : null);
                var logical = Alloc();
                var logicalStop = Stopwatch.GetTimestamp();
                events.Send("logical");
                if (w.Inject) Inject(w.Count * s.Concurrency);
                var final = WaitDrain(capture);
                events.Wait("drained");
                final = final.Empty ? WaitDrain(capture) : final;
                var end = Alloc();
                var stop = Stopwatch.GetTimestamp();
                var cycleEnd = ProcessCycles(p);
                var cpuEnd = Cpu(p);
                var usedCycles = checked(cycleEnd - cycles);
                var timerCounts = NativeAuditDelta(auditBefore, nativeAudit?.Invoke());
                var physicalFlushes = PhysicalAuditDelta(physicalBefore, physicalAudit?.Invoke());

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
                    Exported = tr.Exported - traceStart.Exported, Tagged = tr.Tagged - traceStart.Tagged };
                var ms = meter.Capture().Since(metricStart);
                var writerArms = (writerWait?.Arms ?? 0) - writerStart;
                var spill = SpillSince(captureSpill, spillStart);
                var n = w.Rpc ? w.Count * s.Concurrency : 0;
                var calc = s.FailFirst ? n * 2 : n;
                var valid = work.Error is null && work.Completed == w.Count * s.Concurrency &&
                    work.Success == (s.HasFailure ? 0 : n) && work.Deadline == (s.IsExpiry ? n : 0) &&
                    work.CallerCancel == (s.IsCancel ? n : 0) && work.Items == n * s.ItemCount &&
                    inter.Entered == (s.ClientInterception ? n : 0) && inter.Resumed == (s.ClientSource ? n : 0) &&
                    (!s.ClientSource || n == 0 || inter.Pending > 0) &&
                    policy.Calls == (s.IsCustom && s.FailFirst ? n : 0) && policy.Bad == 0 &&
                    admission.Acquired == (s.HasAdmission ? calc : 0) && admission.Reported == admission.Acquired &&
                    admission.RemoteFailed == (s.HasAdmission && s.FailFirst ? n : 0) && admission.Bad == 0 &&
                    activities.Started == (s.IsActivity || s.IsOtel ? n : 0) && activities.Stopped == activities.Started &&
                    activities.Exported == (s.IsOtel ? n : 0) && activities.Tagged == activities.Stopped &&
                    ms.Matches(s.IsMeter ? n : 0, s.IsMeter ? calc : 0) && (!s.Spill || n == 0 || writerArms > 0);
                LatencyHistogram.Summary? latency = null;
                if (valid && w.Latency)
                {
                    var bins = workers.Histogram();
                    latency = LatencyHistogram.Summarize(bins, n);
                    using var histogram = new BinaryWriter(File.Create(Path.Combine(path, "latency.histogram.bin")));
                    foreach (var count in bins) histogram.Write(count);
                }
                receipts.Add(new { w.Kind, Expected = n, Valid = valid && ValidRaw(s, w, before, logical, end, initial, final),
                    Raw = Raw(time, stop, cpu, cpuEnd, before, logical, end, initial, final),
                    LogicalTicks = logicalStop - time, work.Completed, work.Success, work.Deadline, work.CallerCancel, work.ClientPending,
                    work.Items, WriterWaitArms = writerArms, Spill = spill, Error = work.Error?.ToString(),
                    Interceptor = inter, Policy = policy, Admission = admission,
                    Activity = activities, Meter = ms, Latency = latency, NativeTimerAudit = timerCounts,
                    PhysicalFlushes = physicalFlushes, Offers = w.Rpc && offers is not null ? offers[..w.Count] : null,
                    CpuCycles = usedCycles });
                File.WriteAllText(Path.Combine(path, "client.progress.txt"), w.Kind);
            }
            Save(path, "client.json", new { Meta = meta, Windows = receipts,
                SystemClock = ReferenceEquals(session.RuntimeContext.TimeProvider, TimeProvider.System),
                PositiveItem = HasPositiveItem(session) });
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

    private static void ConfigureSpillRing(SharedMemoryTransportOptions options)
    {
        options.CapacityPerDirectionBytes = 64 * 1024;
        options.SpinCount = 0;
    }

    private static async Task VerifyBatchAsync()
    {
        var endpoint = $"slbatch{Guid.NewGuid():N}";
        var clientClock = new BatchTimerWitness();
        var serverClock = new BatchTimerWitness();
        var delay = TimeSpan.FromMilliseconds(25);
        var serverBuilder = SharpLinkServerBuilder.Create().UseSharedMemory(endpoint)
            .UseTimeProvider(serverClock).UseRpcSessionFlush(16 * 1024, delay);
        serverBuilder.ReplaceService<IRpcAllocationBaseline>(new RpcAllocationBaselineService(1, false));
        await using var server = serverBuilder.Build();
        await using var client = SharpClientBuilder.Create().UseSharedMemory(endpoint).UseTimeProvider(clientClock)
            .UseRpcSessionFlush(16 * 1024, delay).DisableRequestTimeout().Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.StartAsync(timeout.Token).ConfigureAwait(false);
        await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
        var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcAllocationBaseline>(client, timeout.Token).ConfigureAwait(false);
        var clientBefore = clientClock.Created;
        var serverBefore = serverClock.Created;
        foreach (var value in new[] { 42, 513, -17 })
            if (await rpc.AddAsync(0, value).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false) != value)
                throw new InvalidOperationException("The timed batch fixture did not roundtrip.");
        if (clientClock.Created <= clientBefore || serverClock.Created <= serverBefore)
            throw new InvalidOperationException("Both pumps must arm the explicit batch timer.");
        Console.WriteLine("Real SHM calls arm the explicit batch timer on both peers.");
    }

    private static async Task VerifySpillAsync()
    {
        const string mode = "shm-spill-c1";
        var endpoint = $"slverify{Guid.NewGuid():N}";
        var serverBuilder = SharpLinkServerBuilder.Create().UseSharedMemory(endpoint, ConfigureSpillRing);
        serverBuilder.ReplaceService<ILocalModes>(new LocalModesService(new(mode)));
        await using var server = serverBuilder.Build();
        await using var client = SharpClientBuilder.Create().UseSharedMemory(endpoint, ConfigureSpillRing)
            .UseRequestTimeout().Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.StartAsync(timeout.Token).ConfigureAwait(false);
        await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
        var rpc = await BenchmarkEnvironment.PrepareServiceAsync<ILocalModes>(client, timeout.Token).ConfigureAwait(false);
        foreach (var expected in new[] { 42, 513, -17 })
            if (await rpc.SendSpillAsync(new(expected)).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false) != expected)
                throw new InvalidOperationException("The spill fixture did not roundtrip.");
        Console.WriteLine("The 96 KiB spill payload roundtrips through the 64 KiB rings.");
    }

    private static SharedMemoryPipeReader? GetSharedMemoryReader(Shape shape, RpcSession session)
    {
        if (!shape.SharedMemory)
            return null;

        // Setup-only verification. Do not reflect on the measured path.
        var field = typeof(RpcSession).GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field?.GetValue(session) is not SharedMemoryTransportConnection { Input: SharedMemoryPipeReader reader })
            throw new InvalidOperationException("The prepared session did not use the Windows shared-memory reader.");
        return reader;
    }

    private static Func<(long Drains, long Bytes, long SpaceContinuations)>? GetSpillCapture(Shape shape, RpcSession session)
    {
        if (!shape.Spill)
            return null;
        var field = typeof(RpcSession).GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field?.GetValue(session) is not SharedMemoryTransportConnection { Output: SharedMemoryPipeWriter writer })
            throw new InvalidOperationException("No writer to reconcile spill exposure.");
        var method = typeof(SharedMemoryPipeWriter).GetMethod(
            "CaptureExperimentSpill", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("No leaf spill witness was installed in this arm.");
        return method.CreateDelegate<Func<(long, long, long)>>(writer);
    }

    private static object SpillSince(Func<(long Drains, long Bytes, long SpaceContinuations)>? capture,
        (long Drains, long Bytes, long SpaceContinuations) start)
    {
        var stop = capture?.Invoke() ?? default;
        return new
        {
            Drains = stop.Drains - start.Drains,
            Bytes = stop.Bytes - start.Bytes,
            PendingWaits = stop.SpaceContinuations - start.SpaceContinuations
        };
    }

    private static object Metadata(Shape s, Process p, ulong mask, RpcSession session, Guid physical, LocalMeter meter,
        string? pipeName, SharpLinkRpcSessionFlushPolicySnapshot? observedPolicy = null) =>
        new { Mode = s.Name, s.Concurrency, Pid = p.Id, Mask = mask, Processors = Environment.ProcessorCount, Stopwatch.Frequency,
            Framework = RuntimeInformation.FrameworkDescription, Runtime = Environment.Version.ToString(),
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(), OS = RuntimeInformation.OSDescription,
            ServerGC = GCSettings.IsServerGC, Tiering = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            Transport = pipeName is null ? "TCP loopback" : "Windows SHM", SharedMemoryName = pipeName,
            BatchSizeThreshold = observedPolicy?.FlushSizeThreshold ??
                (s.BatchWindow ? RpcSessionFlushOptions.Default.FlushSizeThreshold : (int?)null),
            BatchMaxLatencyMs = observedPolicy?.MaxLatency.TotalMilliseconds ??
                (s.BatchWindow ? s.BatchMaxLatency.TotalMilliseconds : (double?)null),
            LocalEndPoint = session.LocalEndPoint?.ToString(),
            RemoteEndPoint = session.RemoteEndPoint?.ToString(), PhysicalSession = physical, session.Id,
            Protocol = session.NegotiatedOptions?.ProtocolMinorVersion, Capabilities = session.NegotiatedCapabilities.ToString(),
            session.NegotiatedMaxFramePayloadBytes, session.NegotiatedOptions?.StreamReceiveWindowBytes,
            session.NegotiatedOptions?.ConnectionReceiveWindowBytes, MeterInstruments = meter.InstrumentCount };

    private static void Save(string path, string file, object value) =>
        File.WriteAllText(Path.Combine(path, file), JsonSerializer.Serialize(value, s_json));
    private static long Alloc() => GC.GetTotalAllocatedBytes(precise: true);
    private static long Cpu(Process p) { p.Refresh(); return p.TotalProcessorTime.Ticks; }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern int QueryProcessCycleTime(nint process, out ulong cycles);

    private static ulong ProcessCycles(Process process)
    {
        if (QueryProcessCycleTime(process.Handle, out var cycles) == 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        return cycles;
    }
    private static void Inject(int n) { for (var i = 0; i < n; i++) Workers.Inject(Injection); }
    private static object Raw(long start, long stop, long cpu, long cpuEnd, long before, long logical, long end,
        Drain initial, Drain final) => new { StartAllocated = before, LogicalAllocated = logical, DrainedAllocated = end,
        Bytes = end - before, LogicalBytes = logical - before, TailBytes = end - logical,
        WallTicks = stop - start, CpuTicks = cpuEnd - cpu, Initial = initial, Final = final };
    private static bool ValidRaw(Shape s, Slot w, long start, long logical, long end, Drain initial, Drain final) =>
        start <= logical && logical <= end && initial.Empty && final.Empty &&
        (!w.Inject || end - logical >= (long)w.Count * s.Concurrency * Injection);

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
    private readonly record struct Drain(bool SameSession, int LogicalOrGlobal, int ConnectionCalls, int ReservationsOrAdmissions,
        int CallCancellations, int BindingUsers, int Streams, int ServiceActive, int CallbackActive,
        long SendBytes, bool SendIdle, bool? SharedMemoryReadWait)
    {
        public bool Empty => SameSession && LogicalOrGlobal == 0 && ConnectionCalls == 0 && ReservationsOrAdmissions == 0 &&
            CallCancellations == 0 && BindingUsers == 0 && Streams == 0 && ServiceActive == 0 && CallbackActive == 0 &&
            SendBytes == 0 && SendIdle && SharedMemoryReadWait is not false;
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
            if (!_items[name].WaitOne(TimeSpan.FromSeconds(75))) throw new TimeoutException(name);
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
