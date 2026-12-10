using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static class Program
{
    private const int Width = 8;
    internal const int StreamItems = 64;
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };
    private static Window[] Plan(bool formal) => formal
        ? [new("warm", 18_000), new("cpu-1", 15_000, Score: true), new("cpu-2", 15_000, Score: true),
           new("warm-tail", 2_000, Tails: true), new("tail-1", 20_000, Tails: true), new("tail-2", 20_000, Tails: true)]
        : [new("smoke", 0), new("smoke-tail", 0, Tails: true)];

    private static CpuCut Cut(Process process)
    {
        long lo = Stopwatch.GetTimestamp();
        process.Refresh();
        long cpu = process.TotalProcessorTime.Ticks;
        return new(lo, cpu, Stopwatch.GetTimestamp());
    }

    private static async Task<int> Main(string[] args)
    {
        if (args is ["product-identity"])
        {
            var product = new[] { typeof(SharpLinkClient), typeof(SharpLinkServer), typeof(RpcSession),
                                  typeof(RpcMethodDescriptor), typeof(Program), typeof(JsonSerializer) }.ToDictionary(
                static type => type.Assembly.GetName().Name!,
                static type => type.Assembly.ManifestModule.ModuleVersionId.ToString());
            Console.WriteLine(JsonSerializer.Serialize(product, s_json));
            return 0;
        }
        if (args is ["histogram-selftest"])
        {
            LatencyHistogram.ValidateLayout();
            Console.WriteLine("positive Int64 QPC domain and P50/P90/P99/P99.9 ranks pass");
            return 0;
        }
        if (!OperatingSystem.IsWindows() || Environment.Version.ToString() != "10.0.15" ||
            Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") != "0" ||
            args is not ["server" or "client", var name, var output, "verify" or "formal", "0" or "3", var maskText] ||
            !ulong.TryParse(maskText, out var expectedMask))
            throw new InvalidOperationException("Use the pinned Windows .NET 10.0.15 launcher.");

        bool formal = args[3] == "formal";
        if (formal && Environment.GetEnvironmentVariable("SHARPLINK_FORMAL_1254_OWNER") != "typed-interceptor-1254-global-shm")
            throw new InvalidOperationException("Use the authorized coordinator, not the role DLL, for formal windows.");
        int depth = args[4] == "0" ? 0 : 1;
#if !TYPED_V4
        Need(depth == 0, "dev cannot enable the new interception chain");
#endif
        try
        {
            Need(!SharpLinkTelemetry.ClientCallsEnabled && !SharpLinkTelemetry.ServerCallsEnabled, "call telemetry must be off");
            using var process = Process.GetCurrentProcess();
            Need(Environment.ProcessorCount == 4 && (ulong)process.ProcessorAffinity.ToInt64() == expectedMask,
                 "CLR or live process affinity no longer matches the four-core invitation");
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var control = new PeerEvents(name + "-ctl", args[0] == "server");
            if (args[0] == "server") await RunServer(name, output, control, startup.Token, process, depth, formal);
            else await RunClient(name, output, control, startup.Token, process, depth, formal);
            Need((ulong)process.ProcessorAffinity.ToInt64() == expectedMask, "process mask changed before exit");
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(output, args[0] + "-error.txt"), error.ToString());
            return 2;
        }
    }

    private static async Task RunServer(string name, string output, PeerEvents control, CancellationToken startup, Process process, int depth, bool formal)
    {
        var builder = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration()
            .UseSharedMemory(name).UseHeartbeat(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10))
            .ReplaceService<IStreamMessageBaseline>(new PlainOutputService());
#if TYPED_V4
        var proof = Install(builder.AddTypedInterceptorRegistration, depth, formal);
#else
        var proof = Array.Empty<ProofPass>();
#endif
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(startup).ConfigureAwait(false);
        File.WriteAllText(Path.Combine(output, "server-listening"), "ready");
        control.Wait(Signal.Attached);
        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        var connection = registry.SnapshotActive().Single();
        var session = connection.Session;
        var reader = Reader(session);
        var physical = connection.NStudyPhysicalIdentity;
        var metadata = Describe("server", session, physical, process, formal);
        Save(output, "server", metadata);
        Drain Capture() => new(
            registry.TryGetValue(session.Id, out var current) && ReferenceEquals(current, connection) &&
                connection.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls,
            server.ActiveCallCountForDiagnostics, connection.ActiveCalls, server.PendingCallAdmissionsForDiagnostics,
            connection.CallCancellations.Count, connection.NStudyBindings.Snapshot().Users, session.StreamManager.ActiveStreamCount,
            session.QueuedSendBytes, session.HasPendingSendPumpIdleWait, reader.HasPendingDataWait);
        var capture = (Func<Drain>)Capture;
        var plan = Plan(formal);
        {
            control.Wait(Signal.Prepare);
            control.Set(Signal.Ready);
            control.Wait(Signal.ProofDone);
            _ = WaitDrain(capture);
            var hits = proof.Select(x => x.Entries).ToArray();
            Need(hits.Length == (formal ? 0 : depth) && hits.All(h => h == Width * StreamItems), "actual Server proof stage counts");
            control.Set(Signal.PureReady);
            var windows = new WindowReport[plan.Length];
            for (var i = 0; i < plan.Length; i++)
            {
                var phase = plan[i];
                var initial = WaitDrain(capture);
                control.Set(Signal.Ready);
                control.Wait(Signal.Start);
                long before = 0;
                CpuCut startCpu = phase.Score ? Cut(process) : default;
                control.Set(Signal.CounterArmed);
                control.Wait(Signal.Logical);
                long logical = 0;
                var final = WaitDrain(capture);
                CpuCut endCpu = phase.Score ? Cut(process) : default;
                long drained = 0;
                windows[i] = Report(phase, null, before, logical, drained, initial, final, startCpu, endCpu, null);
                Save(output, "server-" + phase.Kind, windows[i]);
                control.Set(Signal.Drained);
            }
            Save(output, "arm-server", new CellReport(depth, hits, physical, windows, null));
            control.Set(Signal.CellSaved);
        }

        control.Wait(Signal.Close);
        await connection.SessionTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        await connection.ServiceCleanupTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var limit = Stopwatch.GetTimestamp();
        while (registry.SnapshotOwned().Length != 0)
        {
            if (Stopwatch.GetElapsedTime(limit) > TimeSpan.FromSeconds(6))
                throw new TimeoutException("the Server kept a closed SHM Session");
            await Task.Delay(5).ConfigureAwait(false);
        }
        Save(output, "server-close", new { PhysicalSession = physical, Owned = 0, SessionEnded = true, CleanupCompleted = true });
    }

    private static async Task RunClient(string name, string output, PeerEvents control, CancellationToken startup, Process process, int depth, bool formal)
    {
        var builder = SharpClientBuilder.Create().UseSharedMemory(name)
            .DisableRequestTimeout().UseHeartbeat(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10));
#if TYPED_V4
        var proof = Install(builder.AddTypedInterceptorRegistration, depth, formal);
#else
        var proof = Array.Empty<ProofPass>();
#endif
        await using (var client = (SharpLinkClient)builder.Build())
        {
            await client.ConnectAsync(startup).ConfigureAwait(false);
            var proxy = client.CreateProxy<IStreamMessageBaseline>();
            await proxy.PrepareAsync(TimeSpan.FromSeconds(10), startup).ConfigureAwait(false);
            var selector = client.GetVersionConnections().Single();
            if (!selector.TryGetConnection(out var connection) || selector.ObservedSession is not { } observed)
                throw new InvalidOperationException("client did not prepare a physical SHM Session");
            var physical = observed.PhysicalSessionId;
            var session = connection.Session;
            var reader = Reader(session);
            Save(output, "client", Describe("client", session, physical, process, formal));
            var inspector = (ISharpLinkClientDrainInspector)client;
            Drain Capture() => new(
                client.ReadyConnectionCount == 1 && selector.TryGetConnection(out var current) &&
                    ReferenceEquals(current, connection) && connection.CanAcceptCalls && session.CanAcceptCalls,
                inspector.ActiveCallCount, connection.ActiveCallCount, connection.CallAdmissionReservationCount,
                0, 0, session.StreamManager.ActiveStreamCount, session.QueuedSendBytes,
                session.HasPendingSendPumpIdleWait, reader.HasPendingDataWait);
            var capture = (Func<Drain>)Capture;
            await using var workers = new RpcAllocationBaselineWorkers(proxy.Service, Width);
            control.Set(Signal.Attached);
            var plan = Plan(formal);
            {
                control.Set(Signal.Prepare);
                control.Wait(Signal.Ready);
                var witnessed = workers.RunFixed(1);
                if (witnessed.Error is { } failed)
                    throw new InvalidOperationException("Failed setup-only proof for depth " + depth, failed);
                var hits = proof.Select(x => x.Entries).ToArray();
                Need(witnessed.Completed == Width && hits.Length == (formal ? 0 : depth) && hits.All(h => h == Width * StreamItems),
                    "actual Client proof stage or generated call result");
                _ = WaitDrain(capture);
                control.Set(Signal.ProofDone);
                control.Wait(Signal.PureReady);
                var windows = new WindowReport[plan.Length];
                TailReport? tail = null;
                var pooledHistogram = new int[LatencyHistogram.BucketCount];
                int totalTail = 0;
                for (var i = 0; i < plan.Length; i++)
                {
                    var phase = plan[i];
                    control.Wait(Signal.Ready);
                    var initial = WaitDrain(capture);
                    control.Set(Signal.Start);
                    control.Wait(Signal.CounterArmed);
                    long before = 0;
                    CpuCut startCpu = phase.Score ? Cut(process) : default;
                    long duration = checked(Stopwatch.Frequency * phase.DurationMs / 1000);
                    var result = duration == 0 ? workers.RunFixed(8, phase.Tails) : workers.RunTimed(duration, phase.Tails);
                    long logical = 0;
                    var final = WaitDrain(capture);
                    CpuCut endCpu = phase.Score ? Cut(process) : default;
                    long drained = 0;
                    control.Set(Signal.Logical);
                    control.Wait(Signal.Drained);
                    if (result.Error is not null || result.Completed <= 0 || result.MinPerWorker <= 0
                        || duration == 0 && result.Completed != 8 * Width
                        || duration != 0 && (result.DeadlineQpc - result.StartQpc != duration ||
                            result.EndQpc < result.DeadlineQpc || result.Completed % RpcAllocationBaselineWorkers.Batch != 0))
                        throw new InvalidOperationException("worker did not complete its fixed work or full window", result.Error);

                    TailReport? windowTail = null;
                    if (phase.Tails)
                    {
                        int[] histogram = workers.CollectHistogram();
                        var ranks = LatencyHistogram.Summarize(histogram, result.Completed);
                        if (formal && phase.Kind.StartsWith("tail-", StringComparison.Ordinal))
                        {
                            windowTail = SaveTails(output, phase.Kind, histogram, ranks);
                            for (int bin = 0; bin < histogram.Length; bin++)
                                pooledHistogram[bin] = checked(pooledHistogram[bin] + histogram[bin]);
                            totalTail = checked(totalTail + result.Completed);
                        }
                    }
                    windows[i] = Report(phase, result, before, logical, drained, initial, final, startCpu, endCpu, windowTail);
                    Save(output, "client-" + phase.Kind, windows[i]);
                }
                if (formal)
                    tail = SaveTails(output, "tail-all", pooledHistogram, LatencyHistogram.Summarize(pooledHistogram, totalTail));
                var row = new CellReport(depth, hits, physical, windows, tail);
                Save(output, "arm-client", row);
                control.Wait(Signal.CellSaved);
            }
            Save(output, "client-close", new { PhysicalSession = physical, Final = WaitDrain(capture) });
        }
        control.Set(Signal.Close);
    }


    private static WindowReport Report(Window w, RpcAllocationBaselineWorkers.Result? r, long before, long logical,
        long drained, Drain initial, Drain final, CpuCut startCpu, CpuCut endCpu, TailReport? tail)
    {
        Need(before <= logical && logical <= drained && endCpu.Value100ns >= startCpu.Value100ns, "non-monotone peer counters");
        return new(w.Kind, w.DurationMs, r?.Completed, r?.MinPerWorker, r?.StartQpc ?? 0, r?.DeadlineQpc ?? 0,
            r?.EndQpc ?? 0, before, logical, drained, initial, final, startCpu, endCpu, tail);
    }

    private static TailReport SaveTails(string output, string kind, int[] histogram, LatencyHistogram.Summary ranks)
    {
        string file = kind + "-histogram-int32.bin";
        File.WriteAllBytes(Path.Combine(output, file), MemoryMarshal.AsBytes(histogram.AsSpan()).ToArray());
        return new(ranks.Count, Stopwatch.Frequency, ranks.P50, ranks.P90, ranks.P99, ranks.P999, file, histogram.Length);
    }

    private static SharedMemoryPipeReader Reader(RpcSession session)
    {
        if (typeof(RpcSession).GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(session)
            is not SharedMemoryTransportConnection { Input: SharedMemoryPipeReader reader })
            throw new InvalidOperationException("the live transport is not the real Windows SHM pipe");
        Need(session.NegotiatedOptions is { CompressionBinding: null }, "compression unexpectedly negotiated");
        return reader;
    }

    private static object Describe(string role, RpcSession session, Guid physical, Process process, bool formal) => new
    {
        Role = role, Pid = Environment.ProcessId, PhysicalSession = physical, Formal = formal,
        Mask = (ulong)process.ProcessorAffinity.ToInt64(), Environment.ProcessorCount, QpcFrequency = Stopwatch.Frequency,
        Transport = "Windows SHM", StreamItems, Runtime = RuntimeInformation.FrameworkDescription,
        Architecture = RuntimeInformation.ProcessArchitecture.ToString(), Width,
        SystemTextJson = typeof(JsonSerializer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
        SessionProtocol = session.NegotiatedOptions!.ProtocolMinorVersion,
        session.NegotiatedMaxFramePayloadBytes, Compression = false,
        ClientCallsObserved = SharpLinkTelemetry.ClientCallsEnabled, ServerCallsObserved = SharpLinkTelemetry.ServerCallsEnabled,
        Product = new[] { typeof(SharpLinkClient), typeof(SharpLinkServer), typeof(RpcSession), typeof(RpcMethodDescriptor), typeof(Program), typeof(JsonSerializer) }
            .Select(t => new { Name = t.Assembly.GetName().Name, Mvid = t.Assembly.ManifestModule.ModuleVersionId, t.Assembly.Location }),
    };

    private static Drain WaitDrain(Func<Drain> capture)
    {
        var start = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (true)
        {
            var d = capture();
            if (d.Empty) return d;
            if (!d.SameSession || Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(6))
                throw new InvalidOperationException("lost prepared and drained SHM Session: " + d);
            spin.SpinOnce();
        }
    }

    private static void Save(string output, string name, object value)
        => File.WriteAllText(Path.Combine(output, name + ".json"), JsonSerializer.Serialize(value, s_json));
    private static void Need(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }

#if TYPED_V4
    private sealed class PlainPass : ISharpLinkResponseInterceptor<int>
    {
        public int OnResponse(int response, SharpLinkUnaryCallContext context) => response;
    }

    private sealed class ProofPass : ISharpLinkResponseInterceptor<int>
    {
        internal int Entries;
        public int OnResponse(int response, SharpLinkUnaryCallContext context)
        {
            Need(context.Method.Kind == RpcMethodKind.ServerStreaming && context.GetRemainingDeadline() is null &&
                context.Call.Metadata is null or { Count: 0 }, "expected the original stream context");
            Interlocked.Increment(ref Entries);
            return response;
        }
    }

    private static ProofPass[] Install<TBuilder>(Func<SharpLinkInterceptorRegistration, TBuilder> add, int depth, bool formal)
    {
        if (depth == 0)
            return [];
        if (formal)
        {
            add(SharpLinkInterceptorRegistration.ResponseMessages(new PlainPass()));
            return [];
        }
        var proof = new ProofPass();
        add(SharpLinkInterceptorRegistration.ResponseMessages(proof));
        return [proof];
    }

#else
    private sealed class ProofPass
    {
        internal int Entries => 0;
    }
#endif

    private sealed record Window(string Kind, int DurationMs, bool Score = false, bool Tails = false);
    private readonly record struct CpuCut(long BeforeQpc, long Value100ns, long AfterQpc);
    private sealed record WindowReport(string Kind, int DurationMs, int? WorkerCompleted, int? MinPerWorker,
        long RunStartQpc, long RunCutQpc, long RunEndQpc, long BeforeBytes, long LogicalBytes, long EndBytes,
        Drain Initial, Drain Final, CpuCut StartCpu, CpuCut EndCpu, TailReport? Tail);
    private sealed record TailReport(int Count, long Frequency, LatencyHistogram.Bounds P50, LatencyHistogram.Bounds P90,
        LatencyHistogram.Bounds P99, LatencyHistogram.Bounds P999,
        string HistogramFile, int BinCount);
    private sealed record CellReport(int Depth, int[] ProofHits, Guid PhysicalSession, WindowReport[] Windows, TailReport? Tail);
    private readonly record struct Drain(bool SameSession, int LogicalOrGlobal, int Physical, int Reserved,
        int CancellationStates, int BindingUsers, int Streams, long SendBytes, bool SendIdle, bool ReadWait)
    {
        public bool Empty => SameSession && LogicalOrGlobal == 0 && Physical == 0 && Reserved == 0 &&
            CancellationStates == 0 && BindingUsers == 0 && Streams == 0 && SendBytes == 0 && SendIdle && ReadWait;
    }

    private enum Signal { Attached, Prepare, Ready, ProofDone, PureReady, Start, CounterArmed, Logical, Drained, CellSaved, Close }
    private sealed class PeerEvents : IDisposable
    {
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
        private readonly EventWaitHandle[] _events;
        internal PeerEvents(string name, bool server)
        {
            _events = Enum.GetValues<Signal>().Select(s => server
                ? new EventWaitHandle(false, EventResetMode.AutoReset, name + s)
                : EventWaitHandle.OpenExisting(name + s)).ToArray();
        }
        internal void Wait(Signal signal) => Need(_events[(int)signal].WaitOne(s_timeout), "peer wait timed out");
        internal void Set(Signal signal) => Need(_events[(int)signal].Set(), "peer signal failed");
        public void Dispose() { foreach (var handle in _events) handle.Dispose(); }
    }
}

[RpcContract]
public interface IStreamMessageBaseline : IService
{
    IAsyncEnumerable<int> DownloadAsync(int count, CancellationToken cancellationToken = default);
}

[RpcService]
public sealed class PlainOutputService : IStreamMessageBaseline
{
    public async IAsyncEnumerable<int> DownloadAsync(int count,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return i;
        }
    }
}
