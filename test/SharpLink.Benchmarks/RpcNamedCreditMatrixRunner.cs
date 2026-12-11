using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static class RpcNamedCreditMatrixRunner
{
    private const int FixedFlows = 16;
    private const int TimingFlows = 128;
    private static readonly TimeSpan s_watchdog = TimeSpan.FromSeconds(15);
    // Leave room to reap the peer and observe teardown before Python's outer 90s timeout.
    private static readonly TimeSpan s_cellLimit = TimeSpan.FromSeconds(55);
    private enum Command : byte { Prepare = 1, Hold, Release, Begin, End, Stop }

    internal static async Task RunAsync(string[] args)
    {
        if (args is ["peer", var mode])
        {
            await RunServerAsync(mode == "allocation").ConfigureAwait(false);
            return;
        }
        if (args is ["timeout-test-peer"])
        {
            using var output = Console.OpenStandardOutput();
            SendInt(output, Environment.ProcessId);
            await Task.Delay(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            return;
        }
        if (args is ["timeout-self-test"])
        {
            await VerifyPeerTimeoutAsync().ConfigureAwait(false);
            return;
        }
        if (args is not [("allocation" or "performance"), var profile, var path] ||
            profile != "tcp-named-stream-credit512" || Environment.Version.Major != 10)
            throw new ArgumentException("Expected named-credit mode, profile, and report on .NET 10.");
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Build Release before running the feature matrix.");
#else
        var allocation = args[0] == "allocation";
        using var process = Process.Start(CreatePeerStart(args[0])) ??
            throw new InvalidOperationException("Cannot start the separate server process.");
        await RunWithPeerAsync(process, s_watchdog, RunScenarioAsync).ConfigureAwait(false);

        async Task RunScenarioAsync(CancellationTokenSource deadline)
        {
            using var input = process.StandardOutput.BaseStream;
            using var output = process.StandardInput.BaseStream;
            var diagnostics = process.StandardError.ReadToEndAsync();
            using var self = Process.GetCurrentProcess();
            var port = checked((int)ReceiveInt(input));
            await using var client = (SharpLinkClient)SharpClientBuilder.Create()
                .UseTcp(IPAddress.Loopback.ToString(), port)
                .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
                .UseRuntime(RpcNamedCreditMatrixFixture.Configure)
                .DisableRequestTimeout()
                .Build();
            RenewDeadline();
            await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
            var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcNamedCreditMatrix>(
                client, deadline.Token).ConfigureAwait(false);
            var selector = client.GetVersionConnections().Single();
            if (!selector.TryGetConnection(out var connection) || selector.ObservedSession is not { } observed)
                throw new InvalidOperationException("The benchmark did not establish a ready client Session.");
            var flow = RpcNamedCreditMatrixFixture.ResolveFlow(connection.Session);
            RenewDeadline();
            Send(output, Command.Prepare);
            var serverSession = ReceiveGuid(input);
            if (serverSession == Guid.Empty || serverSession != observed.PhysicalSessionId)
                throw new InvalidOperationException("Client and server did not observe the same physical Session.");

            bool ClientDrained() => client.ReadyConnectionCount == 1 && connection.CanAcceptCalls &&
                selector.TryGetConnection(out var current) && ReferenceEquals(current, connection) &&
                ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
                connection.ActiveCallCount == 0 && connection.CallAdmissionReservationCount == 0 &&
                connection.PendingCalls.ActiveCount == 0 && connection.PendingCalls.ActiveInputProducerCount == 0 &&
                SessionDrained(connection.Session, flow);

            // A separate, gated single call is the positive control: no other input can own either waiter.
            RenewDeadline();
            Send(output, Command.Hold);
            ExpectAck(input);
            var witness = ExerciseAsync(rpc, 256, 1);
            int creditWaiters;
            try
            {
                WaitUntil(() => flow.PendingSendCreditWaiterCount == 2 || witness.IsCompleted);
                creditWaiters = flow.PendingSendCreditWaiterCount;
                if (creditWaiters != 2 || witness.IsCompleted ||
                    flow.SendConnectionCredit != RpcNamedCreditMatrixFixture.ConnectionCredit -
                        2 * RpcNamedCreditMatrixFixture.Credit ||
                    connection.Session.PreCreditSerializedBytes != 0 ||
                    connection.Session.PreCreditSerializedWaiterCount != 0)
                    throw new InvalidOperationException("The held input readers did not cause two real sender credit waits.");
                RpcNamedCreditMatrixFixture.RequireBothDirectionsWaiting(flow);
            }
            finally
            {
                if (!deadline.IsCancellationRequested)
                {
                    RenewDeadline();
                    Send(output, Command.Release);
                    ExpectAck(input);
                }
            }
            await witness.WaitAsync(deadline.Token).ConfigureAwait(false);
            await WarmAsync(0, 128).ConfigureAwait(false);
            await WarmAsync(128, 32).ConfigureAwait(false);
            await WarmAsync(1024, 32).ConfigureAwait(false);
            await WarmAsync(0, 128).ConfigureAwait(false);
            WaitUntil(ClientDrained);

            var rows = new List<Window>();
            if (allocation)
            {
                for (var round = 0; round < 2; round++)
                {
                    await MeasureAsync("control", 0, 0).ConfigureAwait(false);
                    await MeasureAsync("fixed-flow", 0, FixedFlows).ConfigureAwait(false);
                    await MeasureAsync("steady-item", round == 0 ? 128 : 1024, FixedFlows).ConfigureAwait(false);
                    await MeasureAsync("steady-item", round == 0 ? 1024 : 128, FixedFlows).ConfigureAwait(false);
                }
            }
            else
            {
                await MeasureAsync("timed-stream", 1024, TimingFlows).ConfigureAwait(false);
            }

            // Explicit join before writing a qualified receipt. Do not count process startup or exit.
            RenewDeadline();
            Send(output, Command.Stop);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException("Named CREDIT server failed: " + await diagnostics.ConfigureAwait(false));
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            var report = new
            {
                schemaVersion = 1,
                featureProfile = profile,
                mode = args[0],
                runtimePatch = Environment.Version.ToString(),
                jit = RuntimeFeature(),
                configuration = "Release",
                shape = "generated-dual-named-input-fixed4",
                transport = "tcp-loopback-two-process",
                runtimeProfile = "Balanced",
                concurrency = 1,
                physicalSession = observed.PhysicalSessionId,
                serverPhysicalSession = serverSession,
                clientPid = Environment.ProcessId,
                serverPid = process.Id,
                creditWitness = new { creditBytes = RpcNamedCreditMatrixFixture.Credit, clientWaiters = creditWaiters,
                    completedItemsPerDirection = 256, directions = new[] { 1, 2 },
                    directionCount = 2, sameSession = true, separateWindow = true },
                frequency = Stopwatch.Frequency,
                windows = rows
            };
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(file, report, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true
            }).ConfigureAwait(false);

            void RenewDeadline()
            {
                deadline.Token.ThrowIfCancellationRequested();
                deadline.CancelAfter(s_watchdog);
            }

            Task WarmAsync(int items, int flows)
            {
                RenewDeadline();
                return ExerciseAsync(rpc, items, flows);
            }

            async Task MeasureAsync(string kind, int items, int flows)
            {
                RenewDeadline();
                WaitUntil(ClientDrained);
                var latencies = allocation ? null : new long[flows];
                Send(output, Command.Begin);
                ExpectAck(input);
                RenewDeadline();
                var start = allocation ? GC.GetTotalAllocatedBytes(true) : 0L;
                var cpu = allocation ? 0 : self.TotalProcessorTime.Ticks;
                var tick = allocation ? 0 : Stopwatch.GetTimestamp();
                await ExerciseAsync(rpc, items, flows, latencies).ConfigureAwait(false);
                var logical = allocation ? GC.GetTotalAllocatedBytes(true) : 0L;
                WaitUntil(ClientDrained);
                var drained = allocation ? GC.GetTotalAllocatedBytes(true) : 0L;
                var elapsed = allocation ? 0 : Stopwatch.GetTimestamp() - tick;
                var cpuTicks = allocation ? 0 : self.TotalProcessorTime.Ticks - cpu;
                RenewDeadline();
                Send(output, Command.End);
                var peer = new Side(ReceiveInt(input), ReceiveInt(input), ReceiveInt(input), ReceiveInt(input), ReceiveInt(input));
                if (peer.Completed != flows)
                    throw new InvalidOperationException("Server completed a different number of flows.");
                rows.Add(new(kind, items, flows, 2L * items * flows, true,
                    new(start, logical, drained, cpuTicks, flows), peer, elapsed, latencies));
            }
        }
#endif
    }

    // One reusable deadline per peer. Killing the child releases a blocked pipe read
    // even if the client is currently in a synchronous IPC exchange. The outer wait
    // also bounds a pending RPC, independently of its configured request timeout.
    private static async Task RunWithPeerAsync(Process process, TimeSpan timeout, Func<CancellationTokenSource, Task> run)
    {
        using var deadline = new CancellationTokenSource();
        using var terminate = deadline.Token.UnsafeRegister(static state => KillPeer((Process)state!), process);
        using var total = new CancellationTokenSource(s_cellLimit);
        using var expire = total.Token.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), deadline);
        Task? work = null;
        deadline.CancelAfter(timeout);
        try
        {
            work = run(deadline);
            await work.WaitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (Exception failure) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Named-credit peer missed its IPC or RPC deadline.", failure);
        }
        finally
        {
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            try { KillPeer(process); }
            finally { await process.WaitForExitAsync().WaitAsync(s_watchdog).ConfigureAwait(false); }
            if (work is { IsCompletedSuccessfully: false })
            {
                // Observe teardown after closing the socket. A broken benchmark task
                // cannot prevent reaping the actual peer.
                try { await work.WaitAsync(s_watchdog).ConfigureAwait(false); }
                catch (Exception) { /* The original scenario failure remains authoritative. */ }
            }
        }
    }

    private static void KillPeer(Process process)
    {
        if (process.HasExited)
            return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
    }

    private static async Task VerifyPeerTimeoutAsync()
    {
        using var process = Process.Start(CreatePeerStart("timeout-test-peer")) ??
            throw new InvalidOperationException("Cannot start timeout-test peer.");
        using var input = process.StandardOutput.BaseStream;
        var announced = 0L;
        var timedOut = false;
        try
        {
            await RunWithPeerAsync(process, s_watchdog, deadline =>
            {
                announced = ReceiveInt(input);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(250));
                _ = ReceiveInt(input);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch (TimeoutException) { timedOut = true; }
        if (!timedOut || announced != process.Id || !process.HasExited)
            throw new InvalidOperationException("Timeout did not reap the real child that announced its PID.");
        Console.WriteLine("RPC_NAMED_CREDIT_TIMEOUT_PEER_REAPED");
    }

    private static bool RuntimeFeature() => System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled;

    private static async Task ExerciseAsync(IRpcNamedCreditMatrix rpc, int count, int flows, long[]? latencies = null)
    {
        if (flows == 0)
            return;
        var left = new RpcNamedCreditMatrixFixture.Source(count, 0);
        var right = new RpcNamedCreditMatrixFixture.Source(count, RpcNamedCreditMatrixFixture.RightOffset);
        for (var i = 0; i < flows; i++)
        {
            var start = latencies is null ? 0 : Stopwatch.GetTimestamp();
            if (await rpc.SendAsync(count, left, right).ConfigureAwait(false) != 2 * count)
                throw new InvalidOperationException("Named stream result count did not match.");
            if (latencies is not null)
                latencies[i] = Stopwatch.GetTimestamp() - start;
        }
    }

    private static async Task RunServerAsync(bool allocation)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        using var self = Process.GetCurrentProcess();
        var service = new RpcNamedCreditMatrixService();
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseRuntime(RpcNamedCreditMatrixFixture.Configure);
        builder.ReplaceService<IRpcNamedCreditMatrix>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync().ConfigureAwait(false);
        SendInt(output, port);
        if (input.ReadByte() != (int)Command.Prepare)
            throw new InvalidOperationException("Missing server prepare command.");
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry ?? throw new InvalidOperationException("Server registry missing.");
        var connection = registry.SnapshotActive().Single();
        var session = connection.Session;
        var flow = RpcNamedCreditMatrixFixture.ResolveFlow(session);
        SendGuid(output, connection.VersionSessionIdentity);

        bool ServerDrained() => registry.TryGetValue(session.Id, out var current) && ReferenceEquals(current, connection) &&
            connection.LifecycleState == ServerConnectionLifecycleState.Ready &&
            server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
            connection.ActiveCalls == 0 && connection.CallCancellations.Count == 0 &&
            connection.PreparedBindings.Snapshot().Users == 0 && SessionDrained(session, flow);

        long start = 0, cpu = 0, completed = 0;
        var inWindow = false;
        try
        {
            for (int value; (value = input.ReadByte()) >= 0;)
            {
                switch ((Command)value)
                {
                    case Command.Hold:
                        service.HoldReaders();
                        Ack(output);
                        break;
                    case Command.Release:
                        service.ReleaseReaders();
                        Ack(output);
                        break;
                    case Command.Begin when !inWindow:
                        WaitUntil(ServerDrained);
                        completed = service.Completed;
                        cpu = allocation ? 0 : self.TotalProcessorTime.Ticks;
                        start = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
                        inWindow = true;
                        Ack(output);
                        break;
                    case Command.End when inWindow:
                        var logical = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
                        WaitUntil(ServerDrained);
                        var drained = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
                        var cpuTicks = allocation ? 0 : self.TotalProcessorTime.Ticks - cpu;
                        var finished = service.Completed - completed;
                        inWindow = false;
                        SendInt(output, start);
                        SendInt(output, logical);
                        SendInt(output, drained);
                        SendInt(output, cpuTicks);
                        SendInt(output, finished);
                        break;
                    case Command.Stop when !inWindow:
                        return;
                    default:
                        throw new InvalidOperationException("Unexpected named-credit control command.");
                }
            }
        }
        finally
        {
            // On STOP, EOF, or a broken IPC exchange, do not leave a service blocked on
            // the deliberate witness gate while the real server drains.
            service.ReleaseReadersIfHeld();
            await server.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
    }

    private static bool SessionDrained(RpcSession session, StreamFlowController flow) =>
        session.CanAcceptCalls && session.QueuedSendBytes == 0 && session.HasPendingSendPumpIdleWait &&
        session.StreamManager.ActiveStreamCount == 0 && session.PreCreditSerializedBytes == 0 &&
        session.PreCreditSerializedWaiterCount == 0 &&
        flow.PendingSendCreditWaiterCount == 0 && flow.ActiveSendStreamCount == 0 &&
        flow.RetainedSendStreamCount == 0 && flow.RetainedReceiveStreamCount == 0 &&
        flow.SendConnectionCredit == RpcNamedCreditMatrixFixture.ConnectionCredit &&
        Volatile.Read(ref ReceiveCredit(flow)) == RpcNamedCreditMatrixFixture.ConnectionCredit;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_receiveConnectionCredit")]
    private static extern ref long ReceiveCredit(StreamFlowController flow);

    private static void WaitUntil(Func<bool> ready)
    {
        var start = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (!ready())
        {
            if (Stopwatch.GetElapsedTime(start) >= s_watchdog)
                throw new TimeoutException("The real credit or original Session drain witness did not arrive.");
            spin.SpinOnce();
        }
    }

    private static ProcessStartInfo CreatePeerStart(string mode)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Host path missing."))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(RpcNamedCreditMatrixRunner).Assembly.Location);
        start.ArgumentList.Add("--rpc-feature-named-credit");
        if (mode == "timeout-test-peer")
        {
            start.ArgumentList.Add(mode);
        }
        else
        {
            start.ArgumentList.Add("peer");
            start.ArgumentList.Add(mode);
        }
        return start;
    }

    private static void Send(Stream stream, Command command) { stream.WriteByte((byte)command); stream.Flush(); }
    private static void Ack(Stream stream) { stream.WriteByte(1); stream.Flush(); }
    private static void ExpectAck(Stream stream)
    {
        if (stream.ReadByte() != 1)
            throw new IOException("Named-credit peer failed before acknowledging the command.");
    }

    private static void SendInt(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        stream.Write(bytes);
        stream.Flush();
    }

    private static long ReceiveInt(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[8];
        stream.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt64LittleEndian(bytes);
    }

    private static void SendGuid(Stream stream, Guid value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes);
        stream.Write(bytes);
        stream.Flush();
    }

    private static Guid ReceiveGuid(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[16];
        stream.ReadExactly(bytes);
        return new(bytes);
    }

    private sealed record Side(long StartAllocatedBytes, long LogicalAllocatedBytes,
        long DrainedAllocatedBytes, long CpuTicks, long Completed);
    private sealed record Window(string Kind, int ItemsPerDirection, int Flows,
        long TotalInputItems, bool SameSessionDrained, Side Client, Side Server,
        long ElapsedTicks, long[]? LatencyTicks);
}
