using System;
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
using static SharpLink.Benchmarks.RpcFeaturePeer;

namespace SharpLink.Benchmarks;

internal static partial class RpcNamedCreditMatrixRunner
{
    private const string Output = "tcp-output-stream-credit512";
    private const string Duplex = "tcp-duplex-stream-credit512";
    private const string Post = "tcp-oneway-stream-credit512";
    private const int FixedFlows = 16;
    private const int TimingFlows = 128;
    internal static async Task RunAsync(string[] args)
    {
        if (args is ["peer", var mode])
        {
            if (mode.StartsWith(RpcNamedControlFeatureRunner.TerminalPrefix, StringComparison.Ordinal) &&
                RpcNamedControlFeatureRunner.Matches(mode[RpcNamedControlFeatureRunner.TerminalPrefix.Length..]))
                await RunServerAsync(true, mode[RpcNamedControlFeatureRunner.TerminalPrefix.Length..]).ConfigureAwait(false);
            else
                await RunServerAsync(mode != "performance" && !RpcNamedControlFeatureRunner.Matches(mode), mode).ConfigureAwait(false);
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
        if (args is not [("allocation" or "performance" or "witness"), var profile, var path] ||
            !(profile == "tcp-named-stream-credit512" && args[0] != "witness" ||
              RpcNamedControlFeatureRunner.Matches(profile) ||
              (args[0] == "allocation" && profile is ("tcp-input-stream-credit512" or Output or Duplex or Post))) ||
            Environment.Version.Major != 10)
            throw new ArgumentException("Expected named-credit mode, profile, and report on .NET 10.");
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Build Release before running the feature matrix.");
#else
        var allocation = args[0] == "allocation";
        var single = profile == "tcp-input-stream-credit512";
        var directions = single ? 1 : 2;
        var directional = profile is Output or Duplex or Post;
        var controlled = RpcNamedControlFeatureRunner.Matches(profile);
        var terminal = allocation && controlled;
        var startInfo = CreatePeerStart("--rpc-feature-named-credit", terminal
            ? RpcNamedControlFeatureRunner.TerminalPrefix + profile : directional || controlled ? profile : args[0]);
        if (args[0] == "witness")
            startInfo.RedirectStandardError = false;
        using var process = Process.Start(startInfo) ??
            throw new InvalidOperationException("Cannot start the separate server process.");
        await RunWithPeerAsync(process, PeerWatchdog, RunScenarioAsync).ConfigureAwait(false);

        async Task RunScenarioAsync(CancellationTokenSource deadline)
        {
            using var input = process.StandardOutput.BaseStream;
            using var output = process.StandardInput.BaseStream;
            var diagnostics = startInfo.RedirectStandardError
                ? process.StandardError.ReadToEndAsync() : Task.FromResult(string.Empty);
            using var self = Process.GetCurrentProcess();
            var port = checked((int)ReceiveInt(input));
            using var caller = profile == RpcNamedControlFeatureRunner.Cancel ? new CancellationTokenSource() : null;
            CancellationToken? controlToken = controlled ? caller?.Token ?? CancellationToken.None : null;
            var builder = SharpLinkClientBuilder.Create()
                .UseTcp(IPAddress.Loopback.ToString(), port)
                .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
                .UseRuntime(RpcNamedCreditMatrixFixture.Configure);
            if (profile == RpcNamedControlFeatureRunner.Deadline)
                builder.UseRequestTimeout(TimeSpan.FromMilliseconds(RpcNamedControlFeatureRunner.DeadlineMs));
            else
                builder.DisableRequestTimeout();
            await using var client = (SharpLinkClient)builder.Build();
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

            var rows = new List<object>();
            object credit;
            long controlledEntries = 0;
            if (directional)
            {
                credit = await MeasureDirectionsAsync(rpc, profile, input, output, connection.Session, flow,
                    ClientDrained, deadline, rows).ConfigureAwait(false);
            }
            else
            {
                if (terminal)
                {
                    controlledEntries = await RpcNamedControlFeatureRunner.MeasureTerminalsAsync(profile, rpc,
                        input, output, connection.Session, flow, ClientDrained, RenewDeadline, rows).ConfigureAwait(false);
                }
                else if (controlled)
                {
                    RenewDeadline();
                    try
                    {
                        await RpcNamedControlFeatureRunner.VerifyTerminalAsync(profile, rpc, input, output,
                            connection.Session, flow, ClientDrained).ConfigureAwait(false);
                    }
                    catch (Exception failure)
                    {
                        Console.Error.WriteLine($"terminal-client failure: {failure}");
                        throw;
                    }
                }

                // A separate, gated single call is the positive control: no other input can own either waiter.
                RenewDeadline();
                Send(output, Command.Hold);
                ExpectAck(input);
                var witness = ExerciseAsync(rpc, single, 256, 1, controlToken: controlToken);
                int creditWaiters;
                try
                {
                    WaitUntil(() => flow.PendingSendCreditWaiterCount == directions || witness.IsCompleted);
                    creditWaiters = flow.PendingSendCreditWaiterCount;
                    if (creditWaiters != directions || witness.IsCompleted ||
                        flow.SendConnectionCredit != RpcNamedCreditMatrixFixture.ConnectionCredit -
                            directions * RpcNamedCreditMatrixFixture.Credit ||
                        connection.Session.PreCreditSerializedBytes != 0 ||
                        connection.Session.PreCreditSerializedWaiterCount != 0)
                        throw new InvalidOperationException("The held input readers did not cause the expected sender credit waits.");
                    RpcNamedCreditMatrixFixture.RequireWaiting(flow, single ? 0b010 : 0b110);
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
                if (terminal || args[0] == "witness")
                {
                    WaitUntil(ClientDrained);
                    if (terminal)
                    {
                        var active = client.GetVersionConnections().Single();
                        if (!active.TryGetConnection(out var live) || !ReferenceEquals(connection, live) ||
                            active.ObservedSession?.PhysicalSessionId != serverSession)
                            throw new InvalidOperationException("Named terminal recovery changed the client Session.");
                    }
                }
                else
                {
                    await WarmAsync(0, 128).ConfigureAwait(false);
                    await WarmAsync(128, 32).ConfigureAwait(false);
                    await WarmAsync(1024, 32).ConfigureAwait(false);
                    await WarmAsync(0, 128).ConfigureAwait(false);
                    WaitUntil(ClientDrained);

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
                }

                credit = new
                {
                    creditBytes = RpcNamedCreditMatrixFixture.Credit,
                    clientWaiters = creditWaiters,
                    completedItemsPerDirection = 256,
                    directions = single ? new[] { 1 } : new[] { 1, 2 },
                    directionCount = directions,
                    sameSession = true,
                    separateWindow = true
                };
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
                shape = profile switch
                {
                    Output => "generated-output-fixed4",
                    Duplex => "generated-duplex-fixed4",
                    Post => "generated-oneway-input-fixed4",
                    _ => single ? "generated-single-input-fixed4" : "generated-dual-named-input-fixed4"
                },
                transport = "tcp-loopback-two-process",
                runtimeProfile = "Balanced",
                concurrency = 1,
                physicalSession = observed.PhysicalSessionId,
                serverPhysicalSession = serverSession,
                clientPid = Environment.ProcessId,
                serverPid = process.Id,
                creditWitness = credit,
                controlWitness = terminal ? RpcNamedControlFeatureRunner.AllocationWitness(profile, controlledEntries)
                    : controlled ? RpcNamedControlFeatureRunner.Witness(profile, controlledEntries) : null,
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
                deadline.CancelAfter(PeerWatchdog);
            }

            Task WarmAsync(int items, int flows)
            {
                RenewDeadline();
                return ExerciseAsync(rpc, single, items, flows, controlToken: controlToken);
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
                await ExerciseAsync(rpc, single, items, flows, latencies, controlToken).ConfigureAwait(false);
                var logical = allocation ? GC.GetTotalAllocatedBytes(true) : 0L;
                WaitUntil(ClientDrained);
                var drained = allocation ? GC.GetTotalAllocatedBytes(true) : 0L;
                var elapsed = allocation ? 0 : Stopwatch.GetTimestamp() - tick;
                var cpuTicks = allocation ? 0 : self.TotalProcessorTime.Ticks - cpu;
                RenewDeadline();
                Send(output, Command.End);
                var peer = new Side(ReceiveInt(input), ReceiveInt(input), ReceiveInt(input), ReceiveInt(input), ReceiveInt(input));
                if (controlled && (controlledEntries = ReceiveInt(input)) != flows)
                    throw new InvalidOperationException("A measured flow did not enter with the required control.");
                if (peer.Completed != flows)
                    throw new InvalidOperationException("Server completed a different number of flows.");
                rows.Add(new Window(kind, items, flows, (long)directions * items * flows, true,
                    new(start, logical, drained, cpuTicks, flows), peer, elapsed, latencies));
            }
        }
#endif
    }

    private static async Task VerifyPeerTimeoutAsync()
    {
        using var process = Process.Start(CreatePeerStart("--rpc-feature-named-credit", "timeout-test-peer")) ??
            throw new InvalidOperationException("Cannot start timeout-test peer.");
        using var input = process.StandardOutput.BaseStream;
        var announced = 0L;
        var timedOut = false;
        try
        {
            await RunWithPeerAsync(process, PeerWatchdog, deadline =>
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

    private static async Task ExerciseAsync(IRpcNamedCreditMatrix rpc, bool single, int count, int flows,
        long[]? latencies = null, CancellationToken? controlToken = null)
    {
        if (flows == 0)
            return;
        var left = new RpcNamedCreditMatrixFixture.Source(count, 0);
        if (single)
        {
            for (var i = 0; i < flows; i++)
                if (await rpc.UploadAsync(count, left).ConfigureAwait(false) != count)
                    throw new InvalidOperationException("Single input result count did not match.");
            return;
        }
        var right = new RpcNamedCreditMatrixFixture.Source(count, RpcNamedCreditMatrixFixture.RightOffset);
        for (var i = 0; i < flows; i++)
        {
            var start = latencies is null ? 0 : Stopwatch.GetTimestamp();
            var send = controlToken is { } token
                ? rpc.SendControlledAsync(count, left, right, token)
                : rpc.SendAsync(count, left, right);
            if (await send.ConfigureAwait(false) != 2 * count)
                throw new InvalidOperationException("Named stream result count did not match.");
            if (latencies is not null)
                latencies[i] = Stopwatch.GetTimestamp() - start;
        }
    }

    private static async Task RunServerAsync(bool allocation, string mode)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        using var self = Process.GetCurrentProcess();
        var control = RpcNamedControlFeatureRunner.Matches(mode) ? new RpcNamedControlFeatureRunner(mode) : null;
        var service = new RpcNamedCreditMatrixService { Control = control };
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

        long start = 0, cpu = 0, completed = 0, outputRequest = 0, admitted = 0;
        var inWindow = false;
        try
        {
            for (int value; (value = input.ReadByte()) >= 0;)
            {
                switch ((Command)value)
                {
                    case Command.Hold:
                        if (mode == Post)
                            service.OpenPosts(-1, 1, 256);
                        service.HoldReaders();
                        Ack(output);
                        if (mode is Output or Duplex)
                        {
                            WaitUntil(() => flow.PendingSendCreditWaiterCount == 1);
                            if (session.PreCreditSerializedBytes != 0 || session.PreCreditSerializedWaiterCount != 0)
                                throw new InvalidOperationException("Output waited on serialization rather than wire credit.");
                            outputRequest = RpcNamedCreditMatrixFixture.RequireWaiting(flow, 0b001);
                            SendInt(output, outputRequest);
                        }
                        break;
                    case Command.Release:
                        if (mode is Output or Duplex && RpcNamedCreditMatrixFixture.RequireWaiting(flow, 0b001) != outputRequest)
                            throw new InvalidOperationException("Output did not remain credit-blocked on the same request.");
                        service.ReleaseReaders();
                        if (mode == Post)
                            WaitUntil(() => service.PostsDrained(held: true));
                        Ack(output);
                        break;
                    case Command.Finish when control is not null && allocation && !inWindow:
                        control.MeasureSignal(input, output, connection, ServerDrained);
                        break;
                    case Command.Finish when control is not null && !inWindow:
                        try
                        {
                            control.VerifySignal(input, output, connection, ServerDrained);
                        }
                        catch (Exception failure)
                        {
                            Console.Error.WriteLine($"terminal-server failure: {failure}");
                            throw;
                        }
                        break;
                    case Command.Finish when mode == Post && !inWindow:
                        service.ReleasePost();
                        WaitUntil(() => service.PostsDrained());
                        WaitUntil(ServerDrained);
                        Ack(output);
                        break;
                    case Command.Begin when !inWindow:
                        WaitUntil(ServerDrained);
                        if (mode == Post)
                            service.OpenPosts(checked((int)ReceiveInt(input)), checked((int)ReceiveInt(input)),
                                checked((int)ReceiveInt(input)));
                        completed = service.Completed;
                        admitted = control?.Admitted ?? 0;
                        cpu = allocation ? 0 : self.TotalProcessorTime.Ticks;
                        start = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
                        inWindow = true;
                        Ack(output);
                        break;
                    case Command.End when inWindow:
                        if (mode == Post)
                            WaitUntil(() => service.PostsDrained());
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
                        if (control is not null)
                            SendInt(output, control.Admitted - admitted);
                        if (mode == Post)
                            SendInt(output, service.PostsRead);
                        break;
                    case Command.Stop when !inWindow:
                        if (control is not null)
                            WaitUntil(ServerDrained);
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
            service.ReleasePost();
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

    private sealed record Side(long StartAllocatedBytes, long LogicalAllocatedBytes,
        long DrainedAllocatedBytes, long CpuTicks, long Completed);
    private sealed record Window(string Kind, int ItemsPerDirection, int Flows,
        long TotalInputItems, bool SameSessionDrained, Side Client, Side Server,
        long ElapsedTicks, long[]? LatencyTicks);
}
