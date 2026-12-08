using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

[assembly: SupportedOSPlatform("linux")]

namespace SharpLink.Benchmarks;

internal static class Program
{
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args is ["allocation-tap-check"])
        {
            using var control = new AllocationTap();
            var positive = control.PositiveControl();
            Console.WriteLine(JsonSerializer.Serialize(new { positive.Pool, positive.Gc, Events = control.Snapshot() }, s_json));
            return positive.Pool && positive.Gc ? 0 : 2;
        }

        if (args.Length != 6 || args[0] is not ("server" or "client") ||
            args[1] is not ("none" or "sampled") ||
            args[5] != "hosted" || !OperatingSystem.IsLinux() ||
            Environment.GetEnvironmentVariable("CI1071_RUNNER_ENVIRONMENT") != "github-hosted")
            throw new ArgumentException("server|client profile output socket expected-affinity hosted");

        var path = args[2];
        Directory.CreateDirectory(path);
        var server = args[0] == "server";
        var sampled = args[1] == "sampled";
        var kind = Environment.GetEnvironmentVariable("CI1071_STREAM_KIND") switch
        {
            "server" => RpcMethodKind.ServerStreaming,
            "duplex" => RpcMethodKind.DuplexStreaming,
            _ => throw new ArgumentException("Expected one frozen stream kind"),
        };
        try
        {
            using var process = Process.GetCurrentProcess();
            var mask = Mask(process);
            if (mask != ulong.Parse(args[4], CultureInfo.InvariantCulture) || Environment.ProcessorCount != BitOperations.PopCount(mask))
                throw new InvalidOperationException("Actual affinity/processor count differs");
            using var events = new PeerEvents(args[3], server);
            var rate = int.Parse(Environment.GetEnvironmentVariable("CI1071_OFFER_RATE")!, CultureInfo.InvariantCulture);
            var cpu = int.Parse(Environment.GetEnvironmentVariable("CI1071_CPU_SECONDS")!, CultureInfo.InvariantCulture);
            if (rate != 360 || cpu != 30) throw new InvalidOperationException("Unfrozen measurement");
            var rounds = File.ReadAllLines(Path.Combine(path, "rounds.txt"));
            if (rounds.Length < 2 || rounds[0] != "cold" || rounds.Distinct().Count() != rounds.Length ||
                rounds.Any(name => name.Length == 0 || name.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))))
                throw new InvalidOperationException("Invalid resident round plan");
            if (server) await RunServer(kind, sampled, path, rounds, events, process, rate).ConfigureAwait(false);
            else
            {
                using var tap = new AllocationTap();
                try { await RunClient(kind, sampled, path, rounds, events, process, rate).ConfigureAwait(false); }
                finally { Save(path, "allocation-events.json", tap.Snapshot()); }
            }
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(path, args[0] + ".error.txt"), e.ToString());
            return 1;
        }
    }

    private static Window[] Plan(string round)
    {
        if (round == "cold") return [new("cold", 0)];
        if (round == "pilot") return [new("warmup", 8), new("cpu", 30)];
        if (round.StartsWith("pair-", StringComparison.Ordinal)) return [new("warmup", 8), new("cpu", 30), new("tail", 30)];
        throw new InvalidOperationException("Unfrozen round");
    }

    private static async Task RunServer(RpcMethodKind kind, bool sampled, string path, string[] rounds, PeerEvents events, Process p, int rate)
    {
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        var streams = new StreamWitness();
        builder.ReplaceService<IPacedOutputStream>(streams);
        var bound = (IPEndPoint)builder.Transport!.LocalEndPoint!;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync().ConfigureAwait(false);
        File.WriteAllText(Path.Combine(path, "server.pid"), p.Id.ToString(CultureInfo.InvariantCulture));
        var portFile = Path.Combine(path, "port.tmp");
        File.WriteAllText(portFile, bound.Port.ToString(CultureInfo.InvariantCulture));
        File.Move(portFile, Path.Combine(path, "port.txt"));
        await RunControlAsync(RunStation).ConfigureAwait(false);

        void RunStation()
        {
            events.Wait("attached");
            var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
                .GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
            var conn = registry.SnapshotActive().Single();
            var session = conn.Session;

            Drain Capture()
            {
                var same = registry.TryGetValue(session.Id, out var current) && ReferenceEquals(current, conn) &&
                    conn.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls;
                return new(same, server.ActiveCallCountForDiagnostics, conn.ActiveCalls, server.PendingCallAdmissionsForDiagnostics,
                    conn.CallCancellations.Count + conn.NStudyBindings.Snapshot().Users, session.StreamManager.ActiveStreamCount,
                    session.QueuedSendBytes, session.HasPendingSendPumpIdleWait,
                    session.PreCreditSerializedBytes, session.PreCreditSerializedWaiterCount);
            }

            var meta = Metadata(kind, sampled, p, session, conn.NStudyPhysicalIdentity, rate);
            foreach (var name in rounds)
            {
                events.Wait("dispatch");
                RunRound(Path.Combine(path, name), Plan(name));
            }
            events.Wait("close");

            void RunRound(string dir, Window[] windowsPlan)
            {
                Directory.CreateDirectory(dir);
                var windows = new List<object>(windowsPlan.Length);
                try
                {
                    foreach (var w in windowsPlan)
                    {
                        var initial = WaitDrain(Capture);
                        var h0 = streams.Capture();
                        events.Send("ready");
                        events.Wait("start");
                        var cpu = Cpu(p);
                        var time = Stopwatch.GetTimestamp();
                        var before = Alloc();
                        events.Send("ack");
                        events.Wait("logical");
                        var logical = Alloc();
                        var final = WaitDrain(Capture, requireIdlePump: true);
                        var end = Alloc();
                        var stop = Stopwatch.GetTimestamp();
                        var cpuEnd = Cpu(p);
                        var h = streams.Capture().Since(h0);
                        var n = h.Calls;
                        var valid = n > 0 && h.Items == n && h.Invalid == 0 && h.Emitted == n * StreamWitness.OutputItems &&
                            initial.Empty && final.Empty && final.SendIdle && end >= logical && logical >= before;
                        windows.Add(new { w.Kind, Expected = n, Valid = valid,
                            Raw = Raw(time, stop, cpu, cpuEnd, before, logical, end, initial, final),
                            Handler = h, Activity = new { Started = 0 } });
                        events.Send("drained");
                    }
                    Save(dir, "server.json", new { Meta = meta, EndMask = Mask(p), Windows = windows });
                    events.Send("saved");
                }
                catch { Save(dir, "server.partial.json", new { Meta = meta, Windows = windows }); throw; }
            }
        }
    }

    private static async Task RunClient(RpcMethodKind kind, bool sampled, string path, string[] rounds, PeerEvents events, Process p, int rate)
    {
        var outer = new BenchInterceptor(outer: true, kind);
        var inner = new BenchInterceptor(outer: false, kind);
        var port = int.Parse(File.ReadAllText(Path.Combine(path, "port.txt")), CultureInfo.InvariantCulture);
        var builder = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseHeartbeat(TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        builder.DisableRequestTimeout().UseTimeProvider(TimeProvider.System);
        builder.AddInterceptor(outer).AddInterceptor(inner);
        await using var client = (SharpLinkClient)builder.Build();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAsync(startup.Token).ConfigureAwait(false);
        var stream = await BenchmarkEnvironment.PrepareServiceAsync<IPacedOutputStream>(client, startup.Token).ConfigureAwait(false);
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var conn) || selector.ObservedSession is not { } peer)
            throw new InvalidOperationException("Missing prepared physical Session");
        var session = conn.Session;
        var serverPid = int.Parse(File.ReadAllText(Path.Combine(path, "server.pid")), CultureInfo.InvariantCulture);
        using var server = Process.GetProcessById(serverPid);
        var counters = new PacedWorkers.PeerCpuReader(p, server);
        using var trace = new TraceWitness(sampled);
        using var invocationCancellation = new CancellationTokenSource();
        using var enumerationCancellation = new CancellationTokenSource();

        Drain Capture()
        {
            var same = client.ReadyConnectionCount == 1 && selector.TryGetConnection(out var current) &&
                ReferenceEquals(current, conn) && conn.CanAcceptCalls;
            return new(same, ((ISharpLinkClientDrainInspector)client).ActiveCallCount, conn.ActiveCallCount,
                conn.CallAdmissionReservationCount, 0, session.StreamManager.ActiveStreamCount,
                session.QueuedSendBytes, session.HasPendingSendPumpIdleWait,
                session.PreCreditSerializedBytes, session.PreCreditSerializedWaiterCount);
        }

        await RunControlAsync(RunStation).ConfigureAwait(false);

        void RunStation()
        {
            var meta = Metadata(kind, sampled, p, session, peer.PhysicalSessionId, rate);
            events.Send("attached");
            Signal(path, "attached");
            Console.WriteLine("attached");
            foreach (var name in rounds)
            {
                if (!string.Equals(Console.ReadLine(), name, StringComparison.Ordinal))
                    throw new IOException("Controller did not request the next prepared round: " + name);
                events.Send("dispatch");
                RunRound(Path.Combine(path, name), Plan(name));
            }
            if (!string.Equals(Console.ReadLine(), "close", StringComparison.Ordinal))
                throw new IOException("No resident close command");
            events.Send("close");

            void RunRound(string dir, Window[] windowsPlan)
            {
                Directory.CreateDirectory(dir);
                var windows = new List<object>(windowsPlan.Length);
                try
                {
                    foreach (var w in windowsPlan)
                    {
                        events.Wait("ready");
                        var initial = WaitDrain(Capture);
                        var worker = new PacedWorkers(stream, kind, w.Seconds, rate, w.Kind == "cpu" ? counters : null, w.IsTail,
                            invocationCancellation.Token, enumerationCancellation.Token);
                        var t0 = trace.Capture();
                        var counts = (Outer: outer.Entered, Inner: inner.Entered, Resumed: outer.Resumed,
                            LaterMoves: inner.LaterMoves, LaterPending: inner.LaterPending);
                        var cpu = Cpu(p);
                        var before = Alloc();
                        var allocationStart = PacedWorkers.AllocationMark.Capture(before);
                        events.Send("start");
                        events.Wait("ack");
                        var time = Stopwatch.GetTimestamp();
                        var (pace, completed, pending, failure) = worker.Run();
                        if (failure is not null || completed != pace.Sent)
                            throw new InvalidOperationException("The generated call did not physically complete", failure);
                        var logical = Alloc();
                        var allocationLogical = PacedWorkers.AllocationMark.Capture(logical);
                        var logicalTicks = Stopwatch.GetTimestamp() - time;
                        events.Send("logical");
                        var final = WaitDrain(Capture, requireIdlePump: true);
                        events.Wait("drained");
                        var end = Alloc();
                        var allocationEnd = PacedWorkers.AllocationMark.Capture(end);
                        var stop = Stopwatch.GetTimestamp();
                        var cpuEnd = Cpu(p);
                        var activities = trace.Capture().Since(t0);
                        var first = outer.Entered - counts.Outer;
                        var second = inner.Entered - counts.Inner;
                        var resumed = outer.Resumed - counts.Resumed;
                        var laterMoves = inner.LaterMoves - counts.LaterMoves;
                        var laterPending = inner.LaterPending - counts.LaterPending;
                        var expectedActivity = sampled ? completed : 0;
                        var valid = completed > 0 && initial.Empty && final.Empty && final.SendIdle && end >= logical && logical >= before &&
                            first == completed && second == completed && resumed == completed &&
                            laterMoves == (StreamWitness.OutputItems - 1) * completed && laterPending <= laterMoves &&
                            activities == new TraceCounts(expectedActivity, expectedActivity, expectedActivity, expectedActivity) &&
                            pace.GateRegistered == completed && pace.GateConsumed == completed &&
                            pace.InputOpened == (kind == RpcMethodKind.ServerStreaming ? 0 : completed) &&
                            pace.InputOpened == pace.InputDisposed;
                        windows.Add(new { w.Kind, Expected = completed, Valid = valid,
                            Raw = Raw(time, stop, cpu, cpuEnd, before, logical, end, initial, final),
                            Allocation = new { Start = allocationStart, Paced = worker.AllocationBySecond, Logical = allocationLogical, End = allocationEnd },
                            LogicalTicks = logicalTicks, Completed = completed, Success = completed, ClientPending = pending,
                            Interceptor = new { Entered = first, Resumed = resumed }, InnerEntered = second, LaterMoves = laterMoves, LaterPending = laterPending, Activity = activities, Pace = pace });
                        if (w.IsTail) worker.SaveTailDistributions(Path.Combine(dir, "tail-ticks.bin"), completed);
                    }
                    events.Wait("saved");
                    Save(dir, "client.json", new { Meta = meta, PeerPidForCpuSamples = serverPid, EndMask = Mask(p), Windows = windows });
                    Signal(dir, "saved");
                    Console.WriteLine("saved:" + Path.GetFileName(dir));
                }
                catch { Save(dir, "client.partial.json", new { Meta = meta, Windows = windows }); throw; }
            }
        }
    }


    private static object Metadata(RpcMethodKind kind, bool sampled, Process p, RpcSession session, Guid physical, int rate) =>
        new { Mode = sampled ? "sampled" : "none", Kind = kind.ToString(), Pid = p.Id, Mask = Mask(p), Processors = Environment.ProcessorCount, OfferRate = rate,
            ControlIsThreadPoolThread = Thread.CurrentThread.IsThreadPoolThread,
            Stopwatch.Frequency, Runtime = Environment.Version.ToString(), Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            ServerGC = GCSettings.IsServerGC, Tiering = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            Transport = "TCP loopback", LocalEndPoint = session.LocalEndPoint?.ToString(), RemoteEndPoint = session.RemoteEndPoint?.ToString(),
            PhysicalSession = physical, session.Id, Protocol = session.NegotiatedOptions?.ProtocolMinorVersion,
            Capabilities = session.NegotiatedCapabilities.ToString(), session.NegotiatedMaxFramePayloadBytes,
            session.NegotiatedOptions?.StreamReceiveWindowBytes, session.NegotiatedOptions?.ConnectionReceiveWindowBytes, MeterInstruments = 0 };

    // Synchronous socket control and pacing must not occupy a ThreadPool
    // worker needed to make progress on the measured RPCs.
    private static Task RunControlAsync(Action drive)
        => Task.Factory.StartNew(drive, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static ulong Mask(Process p) => unchecked((ulong)p.ProcessorAffinity.ToInt64());
    private static long Alloc() => GC.GetTotalAllocatedBytes(precise: true);
    private static long Cpu(Process p) { p.Refresh(); return p.TotalProcessorTime.Ticks; }
    private static void Save(string path, string name, object receipt) =>
        File.WriteAllText(Path.Combine(path, name), JsonSerializer.Serialize(receipt, s_json));
    private static void Signal(string path, string name)
    {
        var temp = Path.Combine(path, name + ".tmp");
        File.WriteAllText(temp, name);
        File.Move(temp, Path.Combine(path, name + ".txt"));
    }
    private static object Raw(long time, long stop, long cpu, long cpuEnd,
        long start, long logical, long end, Drain initial, Drain final) =>
        new { StartAllocated = start, LogicalAllocated = logical, DrainedAllocated = end,
            Bytes = end - start, LogicalBytes = logical - start, TailBytes = end - logical,
            WallTicks = stop - time, CpuTicks = cpuEnd - cpu, Initial = initial, Final = final };

    private static Drain WaitDrain(Func<Drain> capture, bool requireIdlePump = false)
    {
        var start = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (true)
        {
            var current = capture();
            if ((current.Empty && (!requireIdlePump || current.SendIdle)) || !current.SameSession || Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(7))
                return current;
            spin.SpinOnce();
        }
    }

    private readonly record struct Window(string Kind, int Seconds)
    {
        internal bool IsTail => Kind == "tail";
    }

    private readonly record struct Drain(bool SameSession, int Logical, int Physical, int Reservations, int LeaseUsers,
        int Streams, long SendBytes, bool SendIdle, long PreCreditBytes, int PreCreditWaiters)
    {
        public bool Empty => SameSession && Logical == 0 && Physical == 0 && Reservations == 0 && LeaseUsers == 0 &&
            Streams == 0 && SendBytes == 0 && PreCreditBytes == 0 && PreCreditWaiters == 0;
    }

    private readonly record struct TraceCounts(int Requested, int Started, int Stopped, int Recorded)
    {
        internal TraceCounts Since(TraceCounts other) =>
            new(Requested - other.Requested, Started - other.Started, Stopped - other.Stopped, Recorded - other.Recorded);
    }

    private sealed class TraceWitness : IDisposable
    {
        private readonly ActivityListener? _listener;
        private int _sampled, _started, _stopped, _recorded;

        internal TraceWitness(bool sample)
        {
            if (!sample) return;
            _listener = new()
            {
                ShouldListenTo = static source => ReferenceEquals(source, SharpLinkTelemetry.ClientActivitySource),
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => Sample(),
                SampleUsingParentId = (ref ActivityCreationOptions<string> _) => Sample(),
                ActivityStarted = activity =>
                {
                    Interlocked.Increment(ref _started);
                },
                ActivityStopped = activity =>
                {
                    if (activity.Recorded && activity.IsAllDataRequested &&
                        activity.GetTagItem("rpc.system") is "sharplink") Interlocked.Increment(ref _recorded);
                    Interlocked.Increment(ref _stopped);
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        private ActivitySamplingResult Sample()
        {
            Interlocked.Increment(ref _sampled);
            return ActivitySamplingResult.AllDataAndRecorded;
        }
        internal TraceCounts Capture() => new(Volatile.Read(ref _sampled), Volatile.Read(ref _started),
            Volatile.Read(ref _stopped), Volatile.Read(ref _recorded));
        public void Dispose() => _listener?.Dispose();
    }

    private sealed class PeerEvents : IDisposable
    {
        private static readonly string[] s_steps = ["attached", "dispatch", "ready", "start", "ack", "logical", "drained", "saved", "close"];
        private readonly Socket? _listen;
        private Socket? _peer;

        internal PeerEvents(string path, bool server)
        {
            var address = new UnixDomainSocketEndPoint(path);
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                if (server) { socket.Bind(address); socket.Listen(1); _listen = socket; }
                else { socket.Connect(address); _peer = socket; }
            }
            catch { socket.Dispose(); throw; }
        }

        private Socket Peer => _peer ??= _listen!.Accept();

        internal void Send(string name)
        {
            Span<byte> value = stackalloc byte[1] { Code(name) };
            SendAll(value);
        }

        internal void Wait(string name)
        {
            Peer.ReceiveTimeout = name is "dispatch" or "close" ? 2_100_000 : name == "logical" ? 120_000 : 75_000;
            Span<byte> value = stackalloc byte[1];
            ReadAll(value);
            if (value[0] != Code(name)) throw new IOException("Incorrect control marker: " + name);
        }

        private void SendAll(ReadOnlySpan<byte> value)
        {
            while (!value.IsEmpty)
            {
                var n = Peer.Send(value);
                if (n <= 0) throw new IOException("Control peer lost");
                value = value[n..];
            }
        }

        private void ReadAll(Span<byte> value)
        {
            while (!value.IsEmpty)
            {
                var n = Peer.Receive(value);
                if (n <= 0) throw new IOException("Control peer lost");
                value = value[n..];
            }
        }

        private static byte Code(string name) => checked((byte)(Array.IndexOf(s_steps, name) + 1));

        public void Dispose() { _peer?.Dispose(); _listen?.Dispose(); }
    }
}

internal static class BenchmarkEnvironment
{
    internal static async ValueTask<T> PrepareServiceAsync<T>(ISharpLinkClient client, CancellationToken token) where T : IService
    {
        var proxy = client.CreateProxy<T>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        return proxy.Service;
    }
}
