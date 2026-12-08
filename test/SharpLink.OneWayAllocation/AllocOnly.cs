using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static partial class Program
{
    // This short local census reports allocations only. It never reads process
    // CPU time or latency, and does not run the formal two-process protocol.
    private static async Task<int> AllocOnlyAsync(string profile)
    {
        var shape = new Shape(profile);
        if (!shape.SharedMemory)
            throw new ArgumentException("Allocation-only census requires a SHM profile.", nameof(profile));

        var name = $"slcensus{Guid.NewGuid():N}";
        var serverBuilder = SharpLinkServerBuilder.Create().UseSharedMemory(name, shape.Spill ? ConfigureSpillRing : null);
        var clientBuilder = SharpClientBuilder.Create().UseSharedMemory(name, shape.Spill ? ConfigureSpillRing : null);
        if (shape.Timed) clientBuilder.UseRequestTimeout(); else clientBuilder.DisableRequestTimeout();
        var serverClock = shape.BatchWindow ? new BatchTimerWitness() : null;
        var clientClock = shape.BatchWindow ? new BatchTimerWitness() : null;
        if (shape.BatchWindow)
        {
            var batch = RpcSessionFlushOptions.Default;
            serverBuilder.UseTimeProvider(serverClock!).UseRpcSessionFlush(batch.FlushSizeThreshold, batch.MaxLatency);
            clientBuilder.UseTimeProvider(clientClock!).UseRpcSessionFlush(batch.FlushSizeThreshold, batch.MaxLatency);
        }
        var plain = new RpcAllocationBaselineService(shape.Concurrency, false);
        var modes = new LocalModesService(shape);
        serverBuilder.ReplaceService<IRpcAllocationBaseline>(plain);
        serverBuilder.ReplaceService<ILocalModes>(modes);
        await using var server = (SharpLinkServer)serverBuilder.Build();
        await using var client = (SharpLinkClient)clientBuilder.Build();
        using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await server.StartAsync(ready.Token).ConfigureAwait(false);
        await client.ConnectAsync(ready.Token).ConfigureAwait(false);
        var plainProxy = shape.Plain
            ? await BenchmarkEnvironment.PrepareServiceAsync<IRpcAllocationBaseline>(client, ready.Token).ConfigureAwait(false)
            : null;
        var modesProxy = shape.Plain
            ? null : await BenchmarkEnvironment.PrepareServiceAsync<ILocalModes>(client, ready.Token).ConfigureAwait(false);
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var c) || selector.ObservedSession is not { } remote)
            throw new InvalidOperationException("Client did not observe the SHM session.");
        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
        var s = registry.SnapshotActive().Single();
        if (s.NStudyPhysicalIdentity != remote.PhysicalSessionId)
            throw new InvalidOperationException("The peers did not agree on the SHM session.");
        var cr = GetSharedMemoryReader(shape, c.Session)!;
        var sr = GetSharedMemoryReader(shape, s.Session)!;
        using var writerArms = shape.Spill ? new WriterWaitWitness() : null;
        await using var workers = new Workers(shape, plainProxy, modesProxy);
        var perWorker = shape.BatchWindow ? 32 : shape.Spill ? 256 : shape.OneWay ? 1024 : 2048 / shape.Concurrency;
        var expected = perWorker * shape.Concurrency;
        var oneWayHandledTarget = 0;

        Drain Capture()
        {
            var same = client.ReadyConnectionCount == 1 && selector.TryGetConnection(out var current) &&
                ReferenceEquals(current, c) && c.CanAcceptCalls && s.Session.CanAcceptCalls &&
                registry.TryGetValue(s.Session.Id, out var observed) && ReferenceEquals(observed, s);
            return new(same,
                ((ISharpLinkClientDrainInspector)client).ActiveCallCount + server.ActiveCallCountForDiagnostics,
                c.ActiveCallCount + s.ActiveCalls, c.CallAdmissionReservationCount + server.PendingCallAdmissionsForDiagnostics,
                s.CallCancellations.Count, s.NStudyBindings.Snapshot().Users,
                c.Session.StreamManager.ActiveStreamCount + s.Session.StreamManager.ActiveStreamCount,
                modes.Active + (shape.OneWay && modes.Capture().Calls < oneWayHandledTarget ? 1 : 0),
                0, c.Session.QueuedSendBytes + s.Session.QueuedSendBytes,
                c.Session.HasPendingSendPumpIdleWait && s.Session.HasPendingSendPumpIdleWait,
                cr.HasPendingDataWait && sr.HasPendingDataWait);
        }
        Func<Drain> capture = Capture;

        AllocationWindow Measure(bool rpc)
        {
            if (!WaitDrain(capture).Empty)
                throw new InvalidOperationException("The SHM session was not drained before the census.");
            var handledStart = shape.Plain ? plain.GetCounts().Calls : modes.Capture().Calls;
            var writerStart = writerArms?.Arms ?? 0;
            var clientStart = clientClock?.Created ?? 0;
            var serverStart = serverClock?.Created ?? 0;
            if (shape.OneWay)
                oneWayHandledTarget = checked(handledStart + (rpc ? expected : 0));
            var before = Alloc();
            var work = workers.Run(perWorker, rpc, latency: false);
            var drained = WaitDrain(capture).Empty;
            var after = Alloc();
            var handled = (shape.Plain ? plain.GetCounts().Calls : modes.Capture().Calls) - handledStart;
            if (work.Error is not null || !drained || work.Completed != expected ||
                work.Success != (rpc ? expected : 0) || handled != work.Success || after < before)
                throw new InvalidOperationException("Census did not observe completed RPCs and physical drain.", work.Error);
            return new(rpc ? "rpc" : "control", work.Success, work.Completed, work.ClientPending, after - before,
                (writerArms?.Arms ?? 0) - writerStart,
                (clientClock?.Created ?? 0) - clientStart, (serverClock?.Created ?? 0) - serverStart);
        }

        _ = Measure(true);
        _ = Measure(true);
        _ = Measure(false);
        var windows = new List<AllocationWindow>(6);
        for (var i = 0; i < 3; i++)
        {
            windows.Add(Measure(false));
            windows.Add(Measure(true));
        }
        Console.WriteLine(JsonSerializer.Serialize(new {
            Kind = "short-alloc-only-shm-same-process",
            Profile = profile, shape.Concurrency, Runtime = Environment.Version.ToString(),
            PhysicalSession = remote.PhysicalSessionId, PeerAllocationScope = "both peers and harness",
            Windows = windows
        }, s_json));
        return 0;
    }

    private readonly record struct AllocationWindow(string Kind, int RpcCompleted, int WorkerOperations, int ClientPending, long Bytes,
        long WriterWaitArms, long ClientBatchTimers, long ServerBatchTimers);
}
