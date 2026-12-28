using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;
using static SharpLink.Benchmarks.RpcFeaturePeer;

namespace SharpLink.Benchmarks;

// Keep the non-cancellable contract unchanged. Only compare cancellation with this overload's own control.
[RpcContract]
public interface IRpcTypedTokenProbe : IService
{
    ValueTask<int> TypedAsync(int value, CancellationToken cancellationToken);
}

internal static class RpcTypedAllocationRunner
{
    private sealed record Cell(bool Client, bool Server, bool Deadline, bool Token = false, string Outcome = "success")
    {
        internal bool VerifyDeadline => Deadline && !Client && !Server;
        internal bool Terminal => Outcome != "success";
        internal int[] Counts => Terminal ? [1, 0, 1, 0, 1, -1] : [512, 0, 128, 512, 0, 512, 128, -1];

        internal static Cell Parse(string name) => name switch
        {
            "tcp-typed-success-000" => new(false, false, false),
            "tcp-typed-success-110" => new(true, true, false),
            "tcp-typed-success-001" => new(false, false, true),
            "tcp-typed-success-111" => new(true, true, true),
            "tcp-typed-success-101" => new(true, false, true),
            "tcp-typed-success-011" => new(false, true, true),
            "tcp-typed-timeout" => new(true, true, true, Outcome: "DeadlineExceeded"),
            "tcp-typed-cancellable-success" => new(true, true, false, Token: true),
            "tcp-typed-cancel" => new(true, true, false, Token: true, Outcome: "caller-cancel"),
            _ => throw new ArgumentException("Unknown typed allocation profile.")
        };

        internal int Expected(int key) => (key + (Server ? 17 : 0)) * (Client ? 3 : 1);
    }

    private sealed class Hook(bool serverSide, bool deadline)
    {
        internal int Hits;

        public int OnResponse(int response, SharpLinkUnaryCallContext context)
        {
            if (Interlocked.Increment(ref Hits) == 1 &&
                (context.GetRemainingDeadline() is { Ticks: > 0 }) != deadline)
                throw new InvalidOperationException("Unexpected typed canary deadline.");
            return serverSide ? response + 17 : response * 3;
        }
    }

    // Window-scoped physical receipt, not the caller's logical ValueTask.
    private sealed class HeldReply : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _source = new() { RunContinuationsAsynchronously = true };
        internal int Registered;
        internal int Consumed;
        internal ValueTask<int> Wait() => new(this, _source.Version);
        internal void Release() => _source.SetResult(0);
        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _source.OnCompleted(continuation, state, token, flags);
            Interlocked.Increment(ref Registered);
        }

        public int GetResult(short token)
        {
            Interlocked.Increment(ref Consumed);
            return _source.GetResult(token);
        }
    }

    private sealed class Probe : IRpcUnaryFeatureProbe, IRpcTypedTokenProbe
    {
        internal int Attempts;
        internal HeldReply? Gate;

        public ValueTask<int> TypedAsync(int value)
        {
            var gate = Volatile.Read(ref Gate);
            Interlocked.Increment(ref Attempts);
            return gate is null ? new(value) : gate.Wait();
        }

        public ValueTask<int> TypedAsync(int value, CancellationToken cancellationToken)
            => TypedAsync(value);

        public ValueTask<int> RetryAsync(int value) => throw new InvalidOperationException("Wrong RPC.");
    }

    private sealed record Side(long StartAllocatedBytes, long LogicalAllocatedBytes, long DrainedAllocatedBytes);
    private readonly record struct CallerSourceCost(int Count, long AllocatedBytes);
    private sealed record Sample(int Id, string Kind, int Calls, int Pending, long Attempts,
        int ClientHits, long ServerHits, bool HeldThroughTerminal, long PhysicalConsumptions, Side Client, Side Server,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallerSourceCost? CallerSource);

    internal static async Task RunAsync(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Typed allocation requires Release.");
#else
        if (args.Length != 2 || Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new ArgumentException("Expected a typed allocation profile and output path on .NET 10 JIT.");
        if (args[0] == "peer")
        {
            await ServeAsync(Cell.Parse(args[1])).ConfigureAwait(false);
            return;
        }
        var cell = Cell.Parse(args[0]);
        using var process = Process.Start(CreatePeerStart("--rpc-feature-typed-allocation", args[0]))
            ?? throw new InvalidOperationException("Cannot start typed allocation peer.");
        await RunWithPeerAsync(process, PeerWatchdog, guard =>
            SampleAsync(process, guard, cell, args[0], args[1])).ConfigureAwait(false);
#endif
    }

    private static async Task SampleAsync(Process process, CancellationTokenSource guard, Cell cell, string profile, string path)
    {
        using var input = process.StandardOutput.BaseStream;
        using var output = process.StandardInput.BaseStream;
        var diagnostics = process.StandardError.ReadToEndAsync();
        var cb = SharpLinkClientBuilder.Create().UseTcp(IPAddress.Loopback.ToString(), checked((int)ReceiveInt(input)))
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        if (cell.Deadline)
            cb.UseRequestTimeout(TimeSpan.FromSeconds(cell.Terminal ? 1 : 5));
        else
            cb.DisableRequestTimeout();
        var hook = new Hook(false, cell.Deadline);
        if (cell.Client)
            cb.AddInterceptor(SharpLinkInterceptorRegistration.Response<int>(hook.OnResponse));

        await using var client = (SharpLinkClient)cb.Build();
        await client.ConnectAsync(guard.Token).ConfigureAwait(false);
        var plain = cell.Token ? null :
            await BenchmarkEnvironment.PrepareServiceAsync<IRpcUnaryFeatureProbe>(client, guard.Token).ConfigureAwait(false);
        var cancellable = !cell.Token ? null :
            await BenchmarkEnvironment.PrepareServiceAsync<IRpcTypedTokenProbe>(client, guard.Token).ConfigureAwait(false);
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var connection) || selector.ObservedSession is not { } observed)
            throw new InvalidOperationException("Missing physical typed Session.");
        Func<bool> drained = () => client.ReadyConnectionCount == 1 && connection.CanAcceptCalls &&
            selector.TryGetConnection(out var active) && ReferenceEquals(connection, active) &&
            ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 && connection.ActiveCallCount == 0 &&
            connection.CallAdmissionReservationCount == 0 && connection.PendingCalls.ActiveCount == 0 &&
            connection.Session.QueuedSendBytes == 0 && connection.Session.HasPendingSendPumpIdleWait;

        ValueTask<int> Call(int key, CancellationToken token) =>
            cell.Token ? cancellable!.TypedAsync(key, token) : plain!.TypedAsync(key);

        using var check = new CancellationTokenSource();
        async Task CheckAsync(int key)
        {
            var hits = hook.Hits;
            if (await Call(key, check.Token).ConfigureAwait(false) != cell.Expected(key) ||
                hook.Hits != hits + (cell.Client ? 1 : 0))
                throw new InvalidOperationException("Typed activation or Session reuse failed.");
            WaitUntil(drained);
        }

        await CheckAsync(-1).ConfigureAwait(false);
        Send(output, Command.Prepare);
        var session = ReceiveGuid(input);
        if (session == Guid.Empty || session != observed.PhysicalSessionId)
            throw new InvalidOperationException("Typed peer Session mismatch.");
        var counts = cell.Counts;
        var windows = new List<Sample>(counts.Length);
        var observeSource = cell.Token || cell.Terminal;
        var key = 0;
        var resampled = false;
        while (windows.Count < counts.Length)
        {
            var id = windows.Count;
            guard.Token.ThrowIfCancellationRequested();
            guard.CancelAfter(PeerWatchdog);
            var count = Math.Max(counts[id], 0);
            var held = cell.Terminal && count != 0;
            // Synchronous, thread-local construction only. Token access, registration,
            // cancellation and disposal are not part of this separate observation.
            var before = observeSource ? GC.GetAllocatedBytesForCurrentThread() : 0;
            using var caller = cell.Token ? new CancellationTokenSource() : null;
            CallerSourceCost? source = observeSource
                ? new(caller is null ? 0 : 1, GC.GetAllocatedBytesForCurrentThread() - before)
                : null;
            var token = caller?.Token ?? default;
            WaitUntil(drained);
            Send(output, Command.Begin);
            SendInt(output, id);
            ExpectAck(input);
            var hits = hook.Hits;
            var pending = 0;
            var start = GC.GetTotalAllocatedBytes(true);
            for (var i = 0; i < count; i++)
            {
                var call = Call(++key, token);
                if (!call.IsCompleted)
                    pending++;
                if (!held)
                {
                    var result = await call.ConfigureAwait(false);
                    if (result != cell.Expected(key))
                        throw new InvalidOperationException(
                            $"Typed result mismatch: profile={profile} window={id} key={key} result={result} expected={cell.Expected(key)}.");
                    continue;
                }

                // One operation per terminal window. No per-call pipe exchanges on successful traffic.
                ExpectAck(input);
                if (call.IsCompleted || connection.PendingCalls.ActiveCount != 1)
                    throw new InvalidOperationException("Terminal occurred before confirmed remote entry.");
                if (cell.Token)
                    caller!.Cancel();
                try
                {
                    _ = await call.ConfigureAwait(false);
                    throw new InvalidOperationException("Held invocation succeeded.");
                }
                catch (OperationCanceledException ex) when (cell.Token && token.IsCancellationRequested &&
                    ex.CancellationToken == token)
                { }
                catch (SharpLinkException ex) when (cell.Deadline && ex.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            }
            var logical = GC.GetTotalAllocatedBytes(true);
            if (held)
                Send(output, Command.Release);
            if (counts[id] < 0)
                GC.KeepAlive(new byte[512]);
            WaitUntil(drained);
            var end = GC.GetTotalAllocatedBytes(true);
            Send(output, Command.End);
            if (ReceiveInt(input) != id)
                throw new InvalidOperationException("Unexpected typed peer window.");
            var attempts = ReceiveInt(input);
            var serverHits = ReceiveInt(input);
            var registered = ReceiveInt(input);
            var consumed = ReceiveInt(input);
            var remote = new Side(ReceiveInt(input), ReceiveInt(input), ReceiveInt(input));
            var clientHits = hook.Hits - hits;
            var expectedClientHits = cell.Client && !held ? count : 0;
            var expectedServerHits = cell.Server ? count : 0;
            var expectedHeld = held ? 1 : 0;
            var kind = id == 0 ? "warmup" : counts[id] < 0 ? "injected-tail" : count == 0 ? "control" : cell.Outcome;
            var sample = new Sample(id, kind, count, pending, attempts, clientHits, serverHits, registered == 1, consumed,
                new Side(start, logical, end), remote, source);
            var countsMatch = attempts == count && registered == expectedHeld && consumed == expectedHeld &&
                clientHits == expectedClientHits && (held ? serverHits >= 0 && serverHits <= count : serverHits == expectedServerHits);
            // The TCP response can win the race with the caller's first IsCompleted read.
            // Keep the rejected evidence in runner.log and issue a whole new window with
            // fresh keys on the same drained session. Never replay an individual RPC.
            if (countsMatch && !resampled && !cell.Terminal && pending > 0 && pending < count &&
                IsOrdered(sample.Client) && IsOrdered(sample.Server) &&
                (cell.Token ? source is { Count: 1, AllocatedBytes: > 0 } : source is null))
            {
                Console.Error.WriteLine(
                    $"Resampling one typed window: profile={profile} completedBeforeObservation={count - pending} original={sample}");
                resampled = true;
                continue;
            }
            if (!countsMatch || pending != count)
                throw new InvalidOperationException(
                    $"Typed calls, pending operations or hook totals differ. profile={profile} window={id} calls={count} " +
                    $"attempts={attempts} pending={pending} registered={registered} consumed={consumed} expectedHeld={expectedHeld} " +
                    $"clientHits={clientHits}/{expectedClientHits} serverHits={serverHits}/{expectedServerHits} held={held}.");
            windows.Add(sample);
        }

        // With both hooks off, no response interceptor can attest the configured deadline.
        // Hold a separate real RPC after all windows, keeping the same 5s policy. The peer
        // watchdog bounds a hang but can never satisfy the RPC exception filter.
        string? deadlineCanary = null;
        if (cell.VerifyDeadline)
        {
            guard.Token.ThrowIfCancellationRequested();
            guard.CancelAfter(PeerWatchdog);
            ExpectAck(input);
            var call = Call(-3, default);
            ExpectAck(input);
            if (call.IsCompleted || connection.PendingCalls.ActiveCount != 1)
                throw new InvalidOperationException("Deadline canary was not pending at physical entry.");
            try
            {
                _ = await call.ConfigureAwait(false);
                throw new InvalidOperationException("Deadline canary completed before release.");
            }
            catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.DeadlineExceeded)
            {
                deadlineCanary = ex.Code.ToString();
            }
            Send(output, Command.Release);
            ExpectAck(input);
            WaitUntil(drained);
        }

        await CheckAsync(-2).ConfigureAwait(false);
        Send(output, Command.Stop);
        await process.WaitForExitAsync(guard.Token).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Typed peer failed: " + await diagnostics.ConfigureAwait(false));
        guard.CancelAfter(Timeout.InfiniteTimeSpan);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, new
        {
            schemaVersion = observeSource ? 2 : 1,
            featureProfile = profile,
            mode = "allocation",
            configuration = "Release",
            runtimePatch = Environment.Version.ToString(),
            jit = true,
            transport = "tcp-loopback-two-process",
            runtimeProfile = "Balanced",
            concurrency = 1,
            clientPid = Environment.ProcessId,
            serverPid = process.Id,
            physicalSession = observed.PhysicalSessionId,
            serverPhysicalSession = session,
            sameSessionDrainedAndReused = true,
            deadlineCanary,
            clientTyped = cell.Client,
            serverTyped = cell.Server,
            deadlineMs = !cell.Deadline ? 0 : cell.Terminal ? 1000 : 5000,
            callerToken = cell.Token,
            outcome = cell.Outcome,
            windows
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }).ConfigureAwait(false);
    }

    private static bool IsOrdered(Side side)
        => side.StartAllocatedBytes >= 0 && side.StartAllocatedBytes <= side.LogicalAllocatedBytes &&
            side.LogicalAllocatedBytes <= side.DrainedAllocatedBytes;

    private static async Task ServeAsync(Cell cell)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var service = new Probe();
        var hook = new Hook(true, cell.Deadline);
        var sb = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        if (cell.Token)
            sb.ReplaceService<IRpcTypedTokenProbe>(service);
        else
            sb.ReplaceService<IRpcUnaryFeatureProbe>(service);
        if (cell.Server)
            sb.AddInterceptor(SharpLinkInterceptorRegistration.Response<int>(hook.OnResponse));
        var port = ((IPEndPoint)sb.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)sb.Build();
        await server.StartAsync().ConfigureAwait(false);
        SendInt(output, port);
        if (input.ReadByte() != (int)Command.Prepare || service.Attempts != 1 ||
            hook.Hits != (cell.Server ? 1 : 0))
            throw new InvalidOperationException("No typed canary.");
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry ?? throw new InvalidOperationException("No registry.");
        var connection = registry.SnapshotActive().Single();
        var session = connection.Session;
        SendGuid(output, connection.VersionSessionIdentity);
        Func<bool> drained = () => registry.TryGetValue(session.Id, out var active) && ReferenceEquals(active, connection) &&
            connection.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls &&
            server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
            connection.ActiveCalls == 0 && connection.CallCancellations.Count == 0 &&
            connection.PreparedBindings.Snapshot().Users == 0 && session.QueuedSendBytes == 0 &&
            session.HasPendingSendPumpIdleWait;
        var counts = cell.Counts;
        var resampledCalls = 0;
        var nextId = 0;
        while (nextId < counts.Length)
        {
            if (input.ReadByte() != (int)Command.Begin)
                throw new InvalidOperationException("Unexpected typed Begin.");
            var id = checked((int)ReceiveInt(input));
            if (id == nextId)
                nextId++;
            else if (!cell.Terminal && resampledCalls == 0 && id >= 0 && id == nextId - 1 && counts[id] > 0)
                resampledCalls = counts[id];
            else
                throw new InvalidOperationException($"Unexpected typed window {id}, expected {nextId}.");
            WaitUntil(drained);
            var count = Math.Max(0, counts[id]);
            var before = service.Attempts;
            var hits = hook.Hits;
            var gate = cell.Terminal && count > 0 ? new HeldReply() : null;
            Volatile.Write(ref service.Gate, gate);
            Func<bool> entered = () => Volatile.Read(ref service.Attempts) >= before + count &&
                (gate is null || Volatile.Read(ref gate.Registered) == 1);
            var start = GC.GetTotalAllocatedBytes(true);
            Ack(output);
            WaitUntil(entered);
            long logical;
            if (gate is not null)
            {
                try
                {
                    Ack(output);
                    if (input.ReadByte() != (int)Command.Release || Volatile.Read(ref gate.Consumed) != 0)
                        throw new InvalidOperationException("Lost held handler before logical terminal.");
                    logical = GC.GetTotalAllocatedBytes(true);
                }
                finally
                {
                    gate.Release();
                    Volatile.Write(ref service.Gate, null);
                }
            }
            else
                logical = GC.GetTotalAllocatedBytes(true);
            if (counts[id] < 0)
                GC.KeepAlive(new byte[512]);
            WaitUntil(drained);
            var end = GC.GetTotalAllocatedBytes(true);
            if (input.ReadByte() != (int)Command.End)
                throw new InvalidOperationException("Missing typed End.");
            SendInt(output, id);
            SendInt(output, service.Attempts - before);
            SendInt(output, hook.Hits - hits);
            SendInt(output, gate is null ? 0 : gate.Registered);
            SendInt(output, gate?.Consumed ?? 0);
            SendInt(output, start);
            SendInt(output, logical);
            SendInt(output, end);
        }
        if (cell.VerifyDeadline)
        {
            var before = service.Attempts;
            var held = new HeldReply();
            Volatile.Write(ref service.Gate, held);
            try
            {
                Ack(output);
                WaitUntil(() => Volatile.Read(ref held.Registered) == 1);
                Ack(output);
                if (input.ReadByte() != (int)Command.Release || Volatile.Read(ref held.Consumed) != 0)
                    throw new InvalidOperationException("Deadline canary did not retain the held physical source.");
            }
            finally
            {
                held.Release();
                Volatile.Write(ref service.Gate, null);
            }
            WaitUntil(drained);
            if (held.Consumed != 1 || service.Attempts != before + 1)
                throw new InvalidOperationException("Deadline canary did not drain exactly once.");
            Ack(output);
        }
        if (input.ReadByte() != (int)Command.Stop ||
            service.Attempts != (cell.VerifyDeadline ? 3 : 2) + counts.Where(n => n > 0).Sum() + resampledCalls)
            throw new InvalidOperationException("Missing post-window Session reuse or unexpected extra attempt.");
        WaitUntil(drained);
        await server.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }
}
