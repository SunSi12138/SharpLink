using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;
using static SharpLink.Benchmarks.RpcFeaturePeer;
using Rss = SharpLink.Benchmarks.RpcSplitResourceSampler;

namespace SharpLink.Benchmarks;

internal static partial class RpcUnarySplitFeatureRunner
{
    private const string Entry = "--rpc-feature-unary-split";
    private const int ReuseKey = -1003;

    private readonly record struct Cell(string Profile, bool Recovered, bool Timed, bool Resource, bool? CaptureScopes, bool Otel)
    {
        internal int Warmup => Timed || Resource ? 512 : 2;
        internal int Count => Timed || Resource ? 1024 : 4;
        internal int PerKey => Recovered ? 2 : 1;
        internal int Canary => Recovered ? RpcUnaryFeatureProbe.Canary : -1002;
        internal int Expected(int key) => Recovered ? (key + 17) * 3 : key;

        internal static Cell Parse(string profile, string mode)
        {
            var recovered = profile switch
            {
                "tcp-unary-idempotent-off-split" => false,
                "tcp-unary-idempotent-retry-deadline-typed-meter-recovered-split" => true,
                _ => throw new ArgumentException("Unknown split Unary profile.")
            };
            var capture = RpcSplitScopeEvidence.Select(mode, recovered);
            var timed = mode switch
            {
                "performance" => true,
                "witness" or "resource" => false,
                _ when capture.HasValue => false,
#if SHARPLINK_OTEL_EVIDENCE
                OtelMode when recovered => false,
#endif
                _ => throw new ArgumentException("Unknown split Unary mode.")
            };
            return new(profile, recovered, timed, mode == "resource", capture, mode == OtelMode);
        }

        internal RpcAllocationMeterWitness OpenMeter() => new(Recovered,
            typeof(IRpcUnaryFeatureProbe), nameof(IRpcUnaryFeatureProbe.RetryAsync), retryOutcomes: Recovered);

        internal void CheckMeter(RpcMeterReceipt receipt, int count, bool server)
        {
            var expected = Recovered ? count : 0;
            if (receipt.Unexpected != 0 ||
                !receipt.Client.Matches(server ? 0 : expected) ||
                !receipt.Server.Matches(server ? 2 * expected : 0, server ? expected : 0) ||
                receipt.Attempts != (server ? 0 : 2 * expected) || receipt.Retries != (server ? 0 : expected))
                throw new InvalidOperationException("Split Unary local Meter side or outcome mismatch: " + receipt);
        }
    }

    private sealed class Hook(bool server) : ISharpLinkResponseInterceptor<int>
    {
        private int _hits;
        internal int Hits => Volatile.Read(ref _hits);
        internal long? CanaryDeadlineTicks { get; private set; }

        public int OnResponse(int response, SharpLinkUnaryCallContext context)
        {
            if (Hits == 0)
            {
                if (response != RpcUnaryFeatureProbe.Canary + (server ? 0 : 17) ||
                    context.GetRemainingDeadline() is not { Ticks: > 0 and <= 50_000_000 } remaining)
                    throw new InvalidOperationException("Missing split Unary typed deadline canary.");
                CanaryDeadlineTicks = remaining.Ticks;
            }
            Interlocked.Increment(ref _hits);
            return server ? response + 17 : response * 3;
        }
    }

    private sealed record Side(long? Frequency, long? ElapsedTicks, long? CpuTicks, RpcMeterReceipt MeterReceipt);
    private sealed record Result(Guid Session, string ServerRuntimePatch, int VerifiedKeys, int Attempts, int Unavailable, int Hits,
        long? DeadlineTicks, Side? Server);

    internal static async Task RunAsync(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Split Unary requires Release.");
#else
        if (args.Length != 3 || Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new ArgumentException("Expected split Unary mode, profile and path on .NET 10 JIT.");
        if (args[0] == "peer" && args[2] != "resource-client")
        {
            await ServeAsync(Cell.Parse(args[1], args[2])).ConfigureAwait(false);
            return;
        }

        if (args[0] == "resource")
        {
            await ObserveResourceAsync(Cell.Parse(args[1], args[0]), args[2]).ConfigureAwait(false);
            return;
        }
        var mode = args[0] == "peer" ? "resource" : args[0];
        var cell = Cell.Parse(args[1], mode);
        var start = CreatePeerStart(Entry, cell.Profile);
        start.ArgumentList.Add(mode);
        using var peer = Process.Start(start) ?? throw new InvalidOperationException("Could not start Unary peer.");
        await RunWithPeerAsync(peer, PeerWatchdog, guard =>
            ClientAsync(peer, guard, cell, args[2])).ConfigureAwait(false);
#endif
    }

    private static async Task ClientAsync(Process peer, CancellationTokenSource guard, Cell cell, string path)
    {
        var diagnostics = peer.StandardError.ReadToEndAsync();
        using var input = peer.StandardOutput.BaseStream;
        using var output = peer.StandardInput.BaseStream;
        var port = checked((int)ReceiveInt(input));
        var serverPid = ReceiveInt(input);
        if (serverPid != peer.Id || serverPid == Environment.ProcessId || ReceiveInt(input) != cell.PerKey ||
            ReceiveInt(input) != cell.Count)
            throw new InvalidOperationException("Unexpected split Unary peer or profile.");
        var hook = new Hook(false);
        var cb = SharpLinkClientBuilder.Create().UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        if (cell.Recovered)
        {
            cb.UseRequestTimeout(TimeSpan.FromSeconds(5));
            cb.UseRetry(options =>
            {
                options.MaxAttempts = 2;
                options.InitialBackoff = TimeSpan.Zero;
                options.MaxBackoff = TimeSpan.Zero;
                options.JitterRatio = 0;
            });
            cb.AddTypedInterceptorRegistration(SharpLinkInterceptorRegistration.Response<int>(hook));
        }
        else
            cb.DisableRequestTimeout();

        await using var client = (SharpLinkClient)cb.Build();
        await client.ConnectAsync(guard.Token).ConfigureAwait(false);
        var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcUnaryFeatureProbe>(client, guard.Token)
            .ConfigureAwait(false);
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var connection) || selector.ObservedSession is not { } observed ||
            observed.PhysicalSessionId == Guid.Empty || !connection.Session.IsPlainTcp)
            throw new InvalidOperationException("No original TCP Session.");
        void Drain()
        {
            WaitUntil(() => client.ReadyConnectionCount == 1 && connection.CanAcceptCalls &&
                ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 && connection.ActiveCallCount == 0 &&
                connection.CallAdmissionReservationCount == 0 && connection.PendingCalls.ActiveCount == 0 &&
                connection.Session.QueuedSendBytes == 0 && connection.Session.HasPendingSendPumpIdleWait);
            // The original selector is a snapshot. Re-enumerate outside the measured window.
            var current = client.GetVersionConnections().Single();
            if (!current.TryGetConnection(out var live) || !ReferenceEquals(live, connection) ||
                current.ObservedSession?.PhysicalSessionId != observed.PhysicalSessionId)
                throw new InvalidOperationException("Split Unary lost the original client connection.");
        }

        if (await rpc.RetryAsync(cell.Canary).ConfigureAwait(false) != cell.Expected(cell.Canary) ||
            hook.Hits != cell.PerKey - 1)
            throw new InvalidOperationException("Wrong split Unary activation.");
        Drain();
        Send(output, Command.Prepare);
        var session = ReceiveGuid(input);
        if (session != observed.PhysicalSessionId)
            throw new InvalidOperationException("Split Unary peers disagree on the prepared Session.");

        using var meter = new LocalObserver(cell, false);
        for (var key = 1; key <= cell.Warmup; key++)
            if (await rpc.RetryAsync(key).ConfigureAwait(false) != cell.Expected(key))
                throw new InvalidOperationException("Wrong split Unary warmup response.");
        Drain();
        var before = meter.Capture();
        before.Check(cell, cell.Warmup, false);
        var hits = hook.Hits;
        if (hits != (cell.PerKey - 1) * (1 + cell.Warmup) || !meter.IsValidMode())
            throw new InvalidOperationException("Wrong split Unary warmup hooks or Meter mode.");

        using var process = Process.GetCurrentProcess();
        var latencies = cell.Timed ? new long[cell.Count] : null;
        guard.CancelAfter(PeerWatchdog);
        Send(output, Command.Begin);
        ExpectAck(input);
        using var observerIn = cell.Resource ? Console.OpenStandardInput() : null;
        using var observerOut = cell.Resource ? Console.OpenStandardOutput() : null;
        if (cell.Resource)
        {
            WarmIdentity(session, false);
            RelayBinding(input, observerOut!, cell.Profile, session, serverPid);
            ExpectAck(observerIn!); // Parent has captured the idle baseline, both peers parked.
        }
        var cpu = cell.Timed ? process.TotalProcessorTime.Ticks : 0;
        var start = cell.Timed || cell.Resource ? Stopwatch.GetTimestamp() : 0;
        for (var i = 0; i < cell.Count; i++)
        {
            var key = cell.Warmup + i + 1;
            var next = cell.Timed ? Stopwatch.GetTimestamp() : 0;
            if (await rpc.RetryAsync(key).ConfigureAwait(false) != cell.Expected(key))
                throw new InvalidOperationException("Wrong split Unary result.");
            if (latencies is not null)
                latencies[i] = Stopwatch.GetTimestamp() - next;
        }
        var logical = cell.Timed || cell.Resource ? Stopwatch.GetTimestamp() : 0;
        long? elapsed = cell.Timed ? logical - start : null;
        long? cpuTicks = cell.Timed ? process.TotalProcessorTime.Ticks - cpu : null;
        Send(output, Command.End);
        Drain();
        if (cell.Resource)
        {
            var clientDrained = Stopwatch.GetTimestamp();
            var serverDrained = ReceiveInt(input);
            SendInt(observerOut!, start);
            SendInt(observerOut!, logical);
            SendInt(observerOut!, clientDrained);
            SendInt(observerOut!, serverDrained);
            ExpectAck(observerIn!); // No reuse, JSON, or identity reads before the settled observation.
            Send(output, Command.Finish);
            Drain();
            RelayBinding(input, observerOut!, cell.Profile, session, serverPid);
        }
        var local = meter.Capture().Since(before);
        local.Check(cell, cell.Count, false);
        var clientHits = hook.Hits - hits;
        var failures = cell.Count * (cell.PerKey - 1);
        if (clientHits != failures || !meter.IsValidMode())
            throw new InvalidOperationException("Wrong client response count or Meter mode.");

        var length = ReceiveInt(input);
        if (length is <= 0 or > 8192)
            throw new IOException("Invalid split Unary receipt length.");
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        var remote = JsonSerializer.Deserialize<Result>(bytes) ?? throw new IOException("No split Unary receipt.");
        if ((remote.Server is null) != cell.Otel)
            throw new InvalidOperationException("Split Unary endpoints used different observers.");
        if (remote.Server is not null)
            cell.CheckMeter(remote.Server.MeterReceipt, cell.Count, true);
        if (remote.Session != session || remote.ServerRuntimePatch != Environment.Version.ToString() ||
            remote.VerifiedKeys != cell.Count ||
            remote.Attempts != cell.Count * cell.PerKey || remote.Unavailable != failures || remote.Hits != failures)
            throw new InvalidOperationException("Wrong split Unary server evidence.");

        // Distinct negative key; recovery also fails once here, outside the sample.
        guard.CancelAfter(PeerWatchdog);
        if (await rpc.RetryAsync(ReuseKey).ConfigureAwait(false) != cell.Expected(ReuseKey) ||
            hook.Hits != hits + clientHits + cell.PerKey - 1)
            throw new InvalidOperationException("Split Unary did not reuse the original connection.");
        Drain();
        meter.Capture().Since(before).Check(cell, cell.Count + 1, false);
        Send(output, Command.Stop);
        if (ReceiveGuid(input) != session)
            throw new InvalidOperationException("Split Unary server Session changed.");
        RpcSplitScopeEvidence? scopes = null;
        if (cell.CaptureScopes is { } capture)
        {
            scopes = ReadFrame<RpcSplitScopeEvidence>(input);
            scopes.Verify(capture, cell.Warmup, cell.Count, remote.Attempts, remote.Unavailable);
        }
#if SHARPLINK_OTEL_EVIDENCE
        var sdk = cell.Otel ? ReadFrame<SdkProof>(input) : null;
#endif
        await peer.WaitForExitAsync(guard.Token).ConfigureAwait(false);
        if (peer.ExitCode != 0)
            throw new InvalidOperationException("Unary peer failed: " + await diagnostics.ConfigureAwait(false));
        guard.CancelAfter(Timeout.InfiniteTimeSpan);
#if SHARPLINK_OTEL_EVIDENCE
        if (sdk is not null)
        {
            await WriteSdkProofAsync(path, cell, remote, clientHits, meter.Proof(local), sdk).ConfigureAwait(false);
            return;
        }
#endif
        if (scopes is not null)
        {
            // No application data, raw IDs, fingerprints or timing fields.
            await using var evidence = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(evidence, new
            {
                schemaVersion = 1,
                mode = scopes.CaptureScopes ? RpcSplitScopeEvidence.On : RpcSplitScopeEvidence.Off,
                warmupOperations = cell.Warmup,
                logicalCompleted = cell.Count,
                remote.VerifiedKeys,
                remote.Attempts,
                remote.Unavailable,
                clientRetries = local.Listener!.Value.Retries,
                clientTypedHits = clientHits,
                serverTypedHits = remote.Hits,
                scopes,
                originalSessionDrainedAndReused = true
            }, JsonOptions).ConfigureAwait(false);
            return;
        }
        var proof = new
        {
            schemaVersion = 1,
            mode = cell.Resource ? "resource" : cell.Timed ? "performance" : "witness",
            featureProfile = cell.Profile,
            configuration = "Release",
            runtimePatch = Environment.Version.ToString(),
            remote.ServerRuntimePatch,
            jit = true,
            runtimeProfile = "Balanced",
            transport = "tcp-loopback-two-process",
            concurrency = 1,
            accounting = "client-server-separate-processes",
            shape = "prepared-generated-unary-int32-to-int32",
            method = "RetryAsync(int)",
            clientPid = Environment.ProcessId,
            serverPid,
            physicalSession = observed.PhysicalSessionId,
            serverPhysicalSession = session,
            sameSessionReused = true,
            clientDrained = true,
            serverDrained = true,
            warmupOperations = cell.Warmup,
            logicalCompleted = cell.Count,
            remote.VerifiedKeys,
            remote.Attempts,
            remote.Unavailable,
            clientTypedHits = clientHits,
            serverTypedHits = remote.Hits,
            clientCanaryDeadlineTicks = hook.CanaryDeadlineTicks,
            serverCanaryDeadlineTicks = remote.DeadlineTicks,
            latencyTicks = latencies,
            client = new Side(cell.Timed ? Stopwatch.Frequency : null, elapsed, cpuTicks, local.Listener!.Value),
            remote.Server
        };
        if (cell.Resource)
        {
            WriteFrame(observerOut!, proof);
            return;
        }
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, proof, JsonOptions).ConfigureAwait(false);
    }

    private static async Task ServeAsync(Cell cell)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var service = new RpcUnaryFeatureProbe(cell.Recovered, false, cell.PerKey);
        var hook = new Hook(true);
        var sb = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        using var scopes = cell.CaptureScopes is { } capture ? new RpcSplitLoggingWitness(capture) : null;
        using var factory = scopes?.CreateFactory();
        if (factory is not null)
            sb.UseLoggerFactory(factory);
        sb.ReplaceService<IRpcUnaryFeatureProbe>(service);
        if (cell.Recovered)
            sb.AddTypedInterceptorRegistration(SharpLinkInterceptorRegistration.Response<int>(scopes is null
                ? hook : new RpcSplitScopeEvidence.Response(hook, scopes, cell.Canary, ReuseKey)));
        var port = ((IPEndPoint)sb.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)sb.Build();
        await server.StartAsync().ConfigureAwait(false);
        SendInt(output, port);
        SendInt(output, Environment.ProcessId);
        SendInt(output, cell.PerKey);
        SendInt(output, cell.Count);

        void Expect(Command command)
        {
            if (input.ReadByte() != (int)command)
                throw new IOException("Unexpected split Unary command: " + command);
        }

        Expect(Command.Prepare);
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry ?? throw new InvalidOperationException("No server registry.");
        var connection = registry.SnapshotActive().Single();
        var session = connection.VersionSessionIdentity;
        if (session == Guid.Empty || !connection.Session.IsPlainTcp)
            throw new InvalidOperationException("Server has no original TCP Session.");

        // Only one client, c1. Every positive key is verified by RpcUnaryFeatureProbe,
        // including the first Unavailable and the second, successful attempt.
        void Check(int keys, int controls)
        {
            WaitUntil(() => registry.TryGetValue(connection.Session.Id, out var active) &&
                ReferenceEquals(active, connection) && connection.VersionSessionIdentity == session &&
                connection.LifecycleState == ServerConnectionLifecycleState.Ready && connection.Session.CanAcceptCalls &&
                server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
                connection.ActiveCalls == 0 && connection.CallCancellations.Count == 0 &&
                connection.PreparedBindings.Snapshot().Users == 0 && connection.Session.QueuedSendBytes == 0 &&
                connection.Session.HasPendingSendPumpIdleWait);
            if (scopes is not null)
                WaitUntil(() => scopes.RequestsDrained);
            var total = keys + controls;
            if (service.VerifiedKeys != keys || service.Attempts != cell.PerKey * total ||
                service.Unavailable != (cell.PerKey - 1) * total || hook.Hits != (cell.PerKey - 1) * total)
                throw new InvalidOperationException("Unexpected split Unary keys, attempts, faults or response hooks.");
        }

        Check(0, 1);
        using var meter = new LocalObserver(cell, true);
        SendGuid(output, session);
        Expect(Command.Begin);
        Check(cell.Warmup, 1);
        var before = meter.Capture();
        before.Check(cell, cell.Warmup, true);
        if (!meter.IsValidMode())
            throw new InvalidOperationException("Invalid server Meter activation.");
        var keys = service.VerifiedKeys;
        var attempts = service.Attempts;
        var unavailable = service.Unavailable;
        var hits = hook.Hits;
        using var process = Process.GetCurrentProcess();
        scopes?.BeginWindow(connection.Session.Id, cell.Count);
        // Own clock, from just before Begin acknowledgement until server-side drain.
        // Block on the pipe instead of polling the service for every handler entry.
        var cpu = cell.Timed ? process.TotalProcessorTime.Ticks : 0;
        var start = cell.Timed ? Stopwatch.GetTimestamp() : 0;
        Ack(output);
        if (cell.Resource)
        {
            WarmIdentity(session, true);
            WriteFrame(output, Rss.Identify(session, true));
        }
        Expect(Command.End);
        Check(cell.Warmup + cell.Count, 1);
        if (cell.Resource)
        {
            SendInt(output, Stopwatch.GetTimestamp());
            Expect(Command.Finish);
            Check(cell.Warmup + cell.Count, 1);
            WriteFrame(output, Rss.Identify(session, true));
        }
        long? elapsed = cell.Timed ? Stopwatch.GetTimestamp() - start : null;
        long? cpuTicks = cell.Timed ? process.TotalProcessorTime.Ticks - cpu : null;
        var local = meter.Capture().Since(before);
        local.Check(cell, cell.Count, true);
        if (!meter.IsValidMode())
            throw new InvalidOperationException("Server Meter mode changed.");
        var result = new Result(session, Environment.Version.ToString(), service.VerifiedKeys - keys, service.Attempts - attempts,
            service.Unavailable - unavailable, hook.Hits - hits, hook.CanaryDeadlineTicks,
            cell.Otel ? null : new Side(cell.Timed ? Stopwatch.Frequency : null, elapsed, cpuTicks, local.Listener!.Value));
        var window = scopes?.EndWindow(connection.Session.Id, result.Attempts);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result);
        SendInt(output, bytes.Length);
        output.Write(bytes);
        output.Flush();

        Expect(Command.Stop);
        Check(cell.Warmup + cell.Count, 2);
        meter.Capture().Since(before).Check(cell, cell.Count + 1, true);
        SendGuid(output, connection.VersionSessionIdentity);
        await server.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (scopes is not null)
            WriteFrame(output, RpcSplitScopeEvidence.Complete(scopes, window!.Value));
#if SHARPLINK_OTEL_EVIDENCE
        if (cell.Otel)
            WriteFrame(output, meter.Proof(local));
#endif
    }
}
