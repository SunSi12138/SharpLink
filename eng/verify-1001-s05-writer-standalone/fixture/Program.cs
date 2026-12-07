using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static class Program
{
    private const int Concurrency = 4;
    private const int WarmBatchN = 131072;
    private const int WarmBatches = 4;
    private const int Warm = WarmBatchN * WarmBatches;
    private const int ProbeN = 4096;
    private const int BlockN = 65536;
    private const int BlockCount = 36;
    private const int N = BlockN * BlockCount;
    private const int LatencyBlockN = 65536;
    private const int LatencyN = LatencyBlockN * BlockCount;

    public static async Task Main(string[] args)
    {
        var proofOnly = args.Length == 5 && args[0] == "--proof";
        if (proofOnly)
            args = args[1..];
        else if (!OperatingSystem.IsLinux() ||
                 Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
                 Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            throw new InvalidOperationException("Formal Linux metrics are GitHub-hosted only; use --proof for function checks.");
        if (args.Length != 4 || args[0] is not ("upload" or "duplex" or "multi") ||
            !int.TryParse(args[1], out var credit) || credit is not (4 or 1_048_576) ||
            !int.TryParse(args[2], out var count) || count != 8)
            throw new ArgumentException("Expected upload|duplex|multi 4|1048576 8 and a new receipt.json path.");
        var mode = args[0];
        var duplex = mode == "duplex";

        const int connectionWindow = 16 * 1024 * 1024;
        var tight = credit == 4;
        var bytesPerFlow = checked(count * sizeof(int));
        var bytesPerBlock = checked(Math.Max(Math.Max(BlockN, LatencyBlockN), WarmBatchN) * bytesPerFlow);
        if ((!tight && bytesPerFlow > credit) || bytesPerBlock > connectionWindow)
            throw new InvalidOperationException("Probe could exhaust credit even before its physical drain.");
        var service = new UploadService();
        var counts = new InputCounts();
        var serverBuilder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        serverBuilder.UseRuntime(options => options.FlowControl.StreamReceiveWindowBytes = credit);
        serverBuilder.ReplaceService<IUploadCreditProbe>(service);
        var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)serverBuilder.Build();
        await server.StartAsync();
        await using var client = (SharpLinkClient)SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseRuntime(options => options.FlowControl.StreamReceiveWindowBytes = credit)
            .DisableRequestTimeout().Build();
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.ConnectAsync(setup.Token);
        var proxy = client.CreateProxy<IUploadCreditProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(15), setup.Token);
        var rpc = proxy.Service;
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var clientConnection) || selector.ObservedSession is not { } peer)
            throw new InvalidOperationException("Prepared TCP client session missing.");
        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        var serverConnection = registry.SnapshotActive().Single();
        var clientSession = clientConnection.Session;
        var serverSession = serverConnection.Session;
        if (peer.PhysicalSessionId == Guid.Empty || peer.PhysicalSessionId != serverConnection.NStudyPhysicalIdentity ||
            !Equals(clientSession.LocalEndPoint, serverSession.RemoteEndPoint) ||
            !Equals(serverSession.LocalEndPoint, clientSession.RemoteEndPoint) ||
            clientSession.CompressionProfile is not null ||
            clientSession.NegotiatedOptions?.StreamReceiveWindowBytes != credit ||
            serverSession.NegotiatedOptions?.StreamReceiveWindowBytes != credit ||
            serverSession.NegotiatedOptions?.ConnectionReceiveWindowBytes != connectionWindow)
            throw new InvalidOperationException("Wrong TCP session or compressor for this probe.");

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var protocol = (RpcSessionProtocolState)typeof(RpcSession).GetField("_protocolState", flags)!.GetValue(serverSession)!;
        var flow = protocol.FlowController!;
        var clientProtocol = (RpcSessionProtocolState)typeof(RpcSession).GetField("_protocolState", flags)!.GetValue(clientSession)!;
        var clientFlow = clientProtocol.FlowController!;
        int WaiterCount() => clientFlow.PendingSendCreditWaiterCount;

        bool IsDrained() =>
            client.ReadyConnectionCount == 1 && selector.TryGetConnection(out var currentClient) &&
            ReferenceEquals(currentClient, clientConnection) && clientConnection.CanAcceptCalls &&
            registry.TryGetValue(serverSession.Id, out var currentServer) && ReferenceEquals(currentServer, serverConnection) &&
            serverSession.CanAcceptCalls &&
            ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
            clientConnection.ActiveCallCount == 0 && clientConnection.CallAdmissionReservationCount == 0 &&
            clientConnection.PendingCalls.NStudyProducerCount == 0 && counts.Active == 0 &&
            server.ActiveCallCountForDiagnostics == 0 && serverConnection.ActiveCalls == 0 &&
            server.PendingCallAdmissionsForDiagnostics == 0 && serverConnection.CallCancellations.Count == 0 &&
            serverConnection.NStudyBindings.Snapshot().Users == 0 && service.Active == 0 &&
            clientSession.StreamManager.ActiveStreamCount == 0 && serverSession.StreamManager.ActiveStreamCount == 0 &&
            clientSession.QueuedSendBytes == 0 && serverSession.QueuedSendBytes == 0 &&
            flow.SendConnectionCredit == connectionWindow && clientFlow.SendConnectionCredit == connectionWindow &&
            flow.ActiveSendStreamCount == 0 && clientFlow.ActiveSendStreamCount == 0 &&
            clientFlow.RetainedSendStreamCount == 0 &&
            flow.RetainedSendStreamCount == 0 && clientSession.PreCreditSerializedBytes == 0 &&
            clientSession.PreCreditSerializedWaiterCount == 0 && WaiterCount() == 0 &&
            clientSession.HasPendingSendPumpIdleWait && serverSession.HasPendingSendPumpIdleWait;

        async Task Drain()
        {
            for (var i = 0; i < 150; i++)
            {
                if (IsDrained()) return;
                await Task.Delay(2).ConfigureAwait(false);
            }
            throw new InvalidOperationException("Original connection and stream owners failed to drain.");
        }

        await Drain();
        if (mode == "multi")
        {
            if (credit != 4 || proofOnly)
                throw new InvalidOperationException("Multi-input control requires formal 4 B credit.");
            const int multiWarm = 32768;
            const int multiCalls = 65536;
            async Task RunMultiWorker(int n)
            {
                for (var i = 0; i < n; i++)
                {
                    var result = await rpc.MultiAsync(new Input(counts, count), new Input(counts, count)).ConfigureAwait(false);
                    if (result != count * (count + 1))
                        throw new InvalidOperationException("Multi-input streams lost or duplicated data.");
                }
            }
            Task MultiBatch(int n) => Task.WhenAll(Enumerable.Range(0, Concurrency).Select(_ => RunMultiWorker(n / Concurrency)));

            var proof = MultiBatch(4096);
            var natural = 0;
            while (!proof.IsCompleted)
            {
                natural = Math.Max(natural, WaiterCount());
                await Task.Delay(1).ConfigureAwait(false);
            }
            await proof;
            await Drain();
            if (natural == 0)
                throw new InvalidOperationException("No genuine wire-credit wait in the multi-input control.");

            await MultiBatch(multiWarm);
            await Drain();
            var beforeStarts = counts.Enumerations;
            var beforeExits = counts.Exits;
            var beforeCalls = service.Calls;
            var beforeItems = service.Items;
            using var multiProcess = Process.GetCurrentProcess();
            var before = Capture(multiProcess, opening: true);
            await MultiBatch(multiCalls);
            await Drain();
            var after = Capture(multiProcess, opening: false);
            if (counts.Enumerations - beforeStarts != multiCalls * 2 || counts.Exits - beforeExits != multiCalls * 2 ||
                service.Calls - beforeCalls != multiCalls * 2 || service.Items - beforeItems != multiCalls * 2 * count ||
                after.Allocated < before.Allocated || after.Time <= before.Time ||
                after.User + after.Kernel <= before.User + before.Kernel)
                throw new InvalidOperationException("Invalid multi-input owner counts or measurement window.");
            await using var multiResult = new FileStream(args[3], FileMode.CreateNew);
            await JsonSerializer.SerializeAsync(multiResult, new {
                Scope = "Short same-runner 4 B two-input control; not full performance qualification",
                Calls = multiCalls, Warm = multiWarm, Credit = credit, Sources = multiCalls * 2,
                BytesPerFlow = (double)(after.Allocated - before.Allocated) / multiCalls,
                Qps = (double)multiCalls * Stopwatch.Frequency / (after.Time - before.Time),
                CpuUs = (double)(after.User + after.Kernel - before.User - before.Kernel) / (10 * multiCalls),
                Naturals = natural, ClientCredit = clientFlow.SendConnectionCredit,
                ServerCredit = flow.SendConnectionCredit
            });
            return;
        }

        int stagedWireWaiters, stagedBudgetWaiters, stagedProduced, stagedExits;
        long stagedBytes;
        var held = Invoke(rpc, counts, true, count, duplex).AsTask();
        try
        {
            await service.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var started = Stopwatch.GetTimestamp();
            do
            {
                stagedWireWaiters = WaiterCount();
                stagedBudgetWaiters = clientSession.PreCreditSerializedWaiterCount;
                stagedBytes = clientSession.PreCreditSerializedBytes;
                stagedProduced = Volatile.Read(ref counts.Produced);
                stagedExits = Volatile.Read(ref counts.Exits);
                if (stagedBudgetWaiters == 0 &&
                    (tight ? stagedWireWaiters == 1 && stagedBytes == sizeof(int) &&
                        stagedProduced == 3 && stagedExits == 0 :
                        stagedWireWaiters == 0 && stagedBytes == 0 &&
                        stagedProduced == count && stagedExits == 1))
                    break;
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(5))
                    throw new InvalidOperationException($"No client third-item witness: wire={stagedWireWaiters}, budget={stagedBudgetWaiters}, staged={stagedBytes}, producer={stagedProduced}/{stagedExits}.");
                await Task.Delay(1).ConfigureAwait(false);
            } while (true);
            if (held.IsCompleted || clientConnection.PendingCalls.ActiveCount != 1 ||
                (tight && clientConnection.PendingCalls.NStudyProducerCount != 1) || serverConnection.ActiveCalls != 1)
                throw new InvalidOperationException("The staged item must belong to the original live call.");
        }
        finally { service.Release.TrySetResult(); }
        if (await held.WaitAsync(TimeSpan.FromSeconds(5)) != count * (count + 1) / 2)
            throw new InvalidOperationException("Wrong held upload result.");
        await Drain();
        // Every measured source is synchronous. Actual suspension here is
        // client wire credit, not application producer allocation or waiting.
        var probeCalls = service.Calls;
        var probeItems = service.Items;
        var probeRegistrations = counts.Enumerations;
        var probeConsumptions = counts.Exits;
        var probe = Batch(rpc, counts, duplex, ProbeN, count);
        var samples = 0;
        var naturalPeak = 0;
        while (!probe.IsCompleted)
        {
            samples++;
            naturalPeak = Math.Max(naturalPeak, WaiterCount());
            await Task.Delay(1).ConfigureAwait(false);
        }
        await probe;
        await Drain();
        var producerRegistrations = counts.Enumerations - probeRegistrations;
        var producerConsumptions = counts.Exits - probeConsumptions;
        if (samples == 0 || (naturalPeak > 0) != tight ||
            service.Calls - probeCalls != ProbeN || service.Items - probeItems != ProbeN * count ||
            producerRegistrations != ProbeN || producerConsumptions != producerRegistrations)
            throw new InvalidOperationException($"The producer/credit probe did not witness its exact shape: wire={naturalPeak}, samples={samples}, credit={credit}.");
        var qualification = new
        {
            NaturalCalls = ProbeN, Samples = samples, NaturalPeakSendWaiters = naturalPeak,
            SourceEnumerations = producerRegistrations, SourceExits = producerConsumptions,
            StagedWireWaiters = stagedWireWaiters, StagedBudgetWaiters = stagedBudgetWaiters,
            StagedBytes = stagedBytes, StagedProduced = stagedProduced, StagedExits = stagedExits,
            ByteBoundPerFlow = bytesPerFlow, ByteBoundPerBlock = bytesPerBlock
        };
        if (proofOnly)
        {
            var proofSamples = new long[2 * Concurrency];
            await Batch(rpc, counts, duplex, Concurrency, count, proofSamples);
            await Drain();
            await Batch(rpc, counts, duplex, Concurrency, count, proofSamples, Concurrency);
            await Drain();
            if (Array.Exists(proofSamples, static value => value <= 0))
                throw new InvalidOperationException("Latency block offsets left unsampled calls.");
            await using var proof = new FileStream(args[3], FileMode.CreateNew);
            await JsonSerializer.SerializeAsync(proof, new
            {
                Scope = "Functional credit qualification; no performance measurement",
                Mode = mode, Count = count, StreamCredit = credit, ConnectionCredit = connectionWindow,
                CreditAfterDrain = flow.SendConnectionCredit, ClientCreditAfterDrain = clientFlow.SendConnectionCredit,
                Qualification = qualification,
                LatencyOffsetsProved = proofSamples.Length
            }, new JsonSerializerOptions { WriteIndented = true });
            return;
        }

        for (var i = 0; i < WarmBatches; i++)
        {
            await Batch(rpc, counts, duplex, WarmBatchN, count);
            await Drain();
        }

        using var process = Process.GetCurrentProcess();
        var affinity = OperatingSystem.IsLinux()
            ? process.ProcessorAffinity.ToInt64()
            : throw new InvalidOperationException("The timing runner must be Linux.");
        var measuredRegistrations = counts.Enumerations;
        var measuredConsumptions = counts.Exits;
        var blocks = new Block[BlockCount];
        var latency = new long[LatencyN];
        var latencyBlocks = new LatencyBlock[BlockCount];
        // Raw and latency work use the same session and are interleaved. Only
        // raw intervals contribute to CPU, QPS and bytes; the tail uses every
        // latency sample from this full series, not its last short interval.
        for (var i = 0; i < BlockCount; i++)
        {
            var blockCalls = service.Calls;
            var blockItems = service.Items;
            var blockRegs = counts.Enumerations;
            var blockGets = counts.Exits;
            var previous = Capture(process, opening: true);
            await Batch(rpc, counts, duplex, BlockN, count);
            var logicalEnd = Stopwatch.GetTimestamp();
            await Drain();
            var current = Capture(process, opening: false);
            if (service.Calls - blockCalls != BlockN || service.Items - blockItems != BlockN * count ||
                counts.Enumerations - blockRegs != BlockN || counts.Exits - blockGets != BlockN ||
                current.Allocated < previous.Allocated || current.Time <= previous.Time ||
                current.User < previous.User || current.Kernel < previous.Kernel ||
                current.GuestTotal <= previous.GuestTotal || current.GuestIdle < previous.GuestIdle ||
                current.GuestSteal < previous.GuestSteal)
                throw new InvalidOperationException($"Invalid measured block {i + 1}.");
            blocks[i] = new(i + 1, BlockN, current.Time - previous.Time, current.Time - logicalEnd,
                current.User - previous.User, current.Kernel - previous.Kernel,
                previous.Allocated, current.Allocated, current.Allocated - previous.Allocated,
                current.Gen0 - previous.Gen0, current.Threads,
                current.GuestIdle - previous.GuestIdle, current.GuestTotal - previous.GuestTotal,
                current.GuestSteal - previous.GuestSteal);

            var latencyCalls = service.Calls;
            var latencyItems = service.Items;
            var latencyRegs = counts.Enumerations;
            var latencyGets = counts.Exits;
            await Batch(rpc, counts, duplex, LatencyBlockN, count, latency, i * LatencyBlockN);
            await Drain();
            if (service.Calls - latencyCalls != LatencyBlockN ||
                service.Items - latencyItems != LatencyBlockN * count ||
                counts.Enumerations - latencyRegs != LatencyBlockN || counts.Exits - latencyGets != LatencyBlockN)
                throw new InvalidOperationException($"Incomplete latency block {i + 1}.");
        }
        var user = blocks.Sum(static b => b.UserTicks);
        var kernel = blocks.Sum(static b => b.KernelTicks);
        var cpu = user + kernel;
        var wall = blocks.Sum(static b => b.WallTicks);
        if (cpu < 5 * TimeSpan.TicksPerSecond || wall < 2 * Stopwatch.Frequency)
            throw new InvalidOperationException("Aggregate raw interval too short for CPU qualification.");
        if (Array.Exists(latency, static value => value <= 0))
            throw new InvalidOperationException("Latency windows did not validate every logical stream.");

        // Optional per-block quantiles expose time drift; the gate uses the
        // pooled P99 of all observations, never a mean of block percentiles.
        for (var i = 0; i < BlockCount; i++)
        {
            var from = i * LatencyBlockN;
            Array.Sort(latency, from, LatencyBlockN);
            latencyBlocks[i] = new(i + 1, LatencyBlockN,
                Quantile(latency, from, LatencyBlockN, .50),
                Quantile(latency, from, LatencyBlockN, .95),
                Quantile(latency, from, LatencyBlockN, .99),
                Quantile(latency, from, LatencyBlockN, .999));
        }
        Array.Sort(latency);
        var p99Ticks = Quantile(latency, 0, LatencyN, .99);
        await using var output = new FileStream(args[3], FileMode.CreateNew);
        await JsonSerializer.SerializeAsync(output, new
        {
            Scope = "GitHub-hosted Linux; prepared TCP; timed generated input; exact physical drain",
            Mode = mode,
            MeasuredSourceEnumerations = counts.Enumerations - measuredRegistrations,
            MeasuredSourceExits = counts.Exits - measuredConsumptions,
            ClientCreditAfterEveryDrain = clientFlow.SendConnectionCredit,
            Count = count, StreamCredit = credit, ConnectionCredit = connectionWindow,
            Qualification = qualification, CreditAfterEveryDrain = flow.SendConnectionCredit,
            Runtime = Environment.Version.ToString(), Concurrency, Warm, WarmBatchN, WarmBatches, N, LatencyN, Blocks = blocks,
            LatencyBlocks = latencyBlocks,
            ProcessorCount = Environment.ProcessorCount, Affinity = affinity,
            ServerGC = GCSettings.IsServerGC, GCLatencyMode = GCSettings.LatencyMode.ToString(),
            Peer = peer.PhysicalSessionId, Client = clientSession.LocalEndPoint?.ToString(),
            Server = serverSession.LocalEndPoint?.ToString(), Frequency = Stopwatch.Frequency,
            Bytes = blocks.Sum(static b => b.Bytes), WallTicks = wall, CpuTicks = cpu,
            UserTicks = user, KernelTicks = kernel,
            GuestIdleJiffies = blocks.Sum(static b => b.GuestIdleJiffies),
            GuestTotalJiffies = blocks.Sum(static b => b.GuestTotalJiffies),
            GuestStealJiffies = blocks.Sum(static b => b.GuestStealJiffies), P99Ticks = p99Ticks
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private readonly record struct Reading(long Time, long Allocated, long User, long Kernel,
        long GuestIdle, long GuestTotal, long GuestSteal, int Gen0, int Threads);

    private static long Quantile(long[] ordered, int start, int count, double p)
        => ordered[start + (int)Math.Ceiling(count * p) - 1];

    private readonly record struct LatencyBlock(int Ordinal, int Calls, long P50Ticks,
        long P95Ticks, long P99Ticks, long P999Ticks);

    private readonly record struct Block(int Ordinal, int Calls, long WallTicks, long DrainTicks,
        long UserTicks, long KernelTicks, long StartAllocated, long EndAllocated, long Bytes,
        int Gen0, int PoolThreads, long GuestIdleJiffies, long GuestTotalJiffies, long GuestStealJiffies);

    private static Reading Capture(Process process, bool opening)
    {
        // Keep the diagnostic /proc allocation outside raw byte counts.
        var time = opening ? 0 : Stopwatch.GetTimestamp();
        var bytes = opening ? 0 : GC.GetTotalAllocatedBytes(precise: true);
        process.Refresh();
        var user = process.UserProcessorTime.Ticks;
        var kernel = process.PrivilegedProcessorTime.Ticks;
        using var reader = new StreamReader("/proc/stat");
        var fields = reader.ReadLine()!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 9 || fields[0] != "cpu")
            throw new InvalidOperationException("Missing aggregate Linux CPU counters.");
        long Read(int n) => long.Parse(fields[n], CultureInfo.InvariantCulture);
        // The first eight jiffy fields already include guest time where applicable.
        var total = Read(1) + Read(2) + Read(3) + Read(4) + Read(5) + Read(6) + Read(7) + Read(8);
        var idle = Read(4);
        var steal = Read(8);
        if (opening)
        {
            bytes = GC.GetTotalAllocatedBytes(precise: true);
            time = Stopwatch.GetTimestamp();
        }
        return new(time, bytes, user, kernel, idle, total, steal, GC.CollectionCount(0), ThreadPool.ThreadCount);
    }

    private static Task Batch(IUploadCreditProbe rpc, InputCounts counts, bool duplex, int n, int count,
        long[]? latency = null, int start = 0)
        => Task.WhenAll(Enumerable.Range(0, Concurrency)
            .Select(lane => RunWorker(rpc, counts, duplex, n / Concurrency, count, latency, start + lane * (n / Concurrency))));

    private static async Task RunWorker(IUploadCreditProbe rpc, InputCounts counts, bool duplex, int n, int count,
        long[]? latency, int offset)
    {
        for (var k = 0; k < n; k++)
        {
            var started = latency is null ? 0 : Stopwatch.GetTimestamp();
            var sum = await Invoke(rpc, counts, false, count, duplex).ConfigureAwait(false);
            if (sum != count * (count + 1) / 2) throw new InvalidOperationException("Wrong upload result.");
            if (latency is not null) latency[offset + k] = Stopwatch.GetTimestamp() - started;
        }
    }

    private static ValueTask<int> Invoke(IUploadCreditProbe rpc, InputCounts counts, bool holdFirst, int n, bool duplex)
        => duplex ? ReadDuplex(rpc.DuplexAsync(holdFirst, new Input(counts, n)))
          : rpc.TimedAsync(holdFirst, new Input(counts, n));

    private static async ValueTask<int> ReadDuplex(IAsyncEnumerable<int> output)
    {
        await using var cursor = output.GetAsyncEnumerator();
        if (!await cursor.MoveNextAsync().ConfigureAwait(false))
            throw new InvalidOperationException("Duplex did not return its sum.");
        var result = cursor.Current;
        if (await cursor.MoveNextAsync().ConfigureAwait(false))
            throw new InvalidOperationException("Duplex returned more than one result.");
        return result;
    }
}
