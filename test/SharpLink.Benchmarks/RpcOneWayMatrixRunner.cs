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
using SharpLink.Server;
using static SharpLink.Benchmarks.RpcFeaturePeer;

namespace SharpLink.Benchmarks;

internal static class RpcOneWayMatrixRunner
{
    // One client issuer. The transport and the server may have many calls in flight.
    private static readonly int[] s_timed = [4096, 32768];
    private static readonly int[] s_counts = [512, 0, 128, 512, 0, 512, 128];
    private const string Profile = "tcp-oneway-plain";
    private const string AckProfile = "tcp-ack-plain";

    internal static async Task RunAsync(string[] args, bool timed)
    {
        var mode = timed ? "performance" : "allocation";
        var counts = timed ? s_timed : s_counts;
        if (args is ["peer", var requested] && requested == mode)
        {
            await RunServerAsync(counts, timed).ConfigureAwait(false);
            return;
        }
        if (args is not [Profile or AckProfile, var path] || (timed && args[0] == AckProfile) ||
            Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new ArgumentException("Expected OneWay or allocation-only ACK and an output path on .NET 10 JIT.");
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Build Release before sampling OneWay.");
#else
        var acknowledged = args[0] == AckProfile;
        using var cpu = timed ? Process.GetCurrentProcess() : null;
        using var process = Process.Start(CreatePeerStart("--rpc-feature-oneway-" + mode, mode))
            ?? throw new InvalidOperationException("Cannot start OneWay server process.");
        await RunWithPeerAsync(process, PeerWatchdog, RunClientAsync).ConfigureAwait(false);

        async Task RunClientAsync(CancellationTokenSource deadline)
        {
            using var input = process.StandardOutput.BaseStream;
            using var output = process.StandardInput.BaseStream;
            var diagnostics = process.StandardError.ReadToEndAsync();
            var port = checked((int)ReceiveInt(input));
            await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
                .UseTcp(IPAddress.Loopback.ToString(), port)
                .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
                .DisableRequestTimeout()
                .Build();
            await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
            var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcOneWayFeatureProbe>(client, deadline.Token)
                .ConfigureAwait(false);
            var selector = client.GetVersionConnections().Single();
            if (!selector.TryGetConnection(out var connection) || selector.ObservedSession is not { } observed)
                throw new InvalidOperationException("No prepared OneWay Session.");
            Send(output, Command.Prepare);
            var serverSession = ReceiveGuid(input);
            if (serverSession == Guid.Empty || serverSession != observed.PhysicalSessionId)
                throw new InvalidOperationException("OneWay peers do not share a Session.");

            Func<bool> drained = () => client.ReadyConnectionCount == 1 && connection.CanAcceptCalls &&
                selector.TryGetConnection(out var current) && ReferenceEquals(current, connection) &&
                ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 && connection.ActiveCallCount == 0 &&
                connection.CallAdmissionReservationCount == 0 && connection.PendingCalls.ActiveCount == 0 &&
                connection.Session.QueuedSendBytes == 0 && connection.Session.HasPendingSendPumpIdleWait;

            // The response-bearing ValueTask must remain pending while the remote handler is held.
            // The pipe only coordinates the gate; successful completion must come over TCP.
            if (acknowledged)
            {
                Send(output, Command.Hold);
                ExpectAck(input);
                var call = rpc.AcknowledgeAsync(-1, 0);
                try
                {
                    ExpectAck(input);
                    if (call.IsCompleted || connection.PendingCalls.ActiveCount != 1)
                        throw new InvalidOperationException("ACK completed before the remote handler returned.");
                }
                finally
                {
                    if (!deadline.IsCancellationRequested)
                        Send(output, Command.Release);
                }
                await call.ConfigureAwait(false);
                WaitUntil(drained);
            }

            var windows = new List<object>(counts.Length);
            for (var id = 0; id < counts.Length; id++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                deadline.CancelAfter(PeerWatchdog);
                var count = counts[id];
                WaitUntil(drained);
                Send(output, Command.Begin);
                SendInt(output, id);
                ExpectAck(input);

                // No delayed handler, per-call timer, task conversion or per-RPC peer handshake.
                var accepted = 0;
                var cpuStart = cpu?.TotalProcessorTime.Ticks ?? 0;
                var start = timed ? Stopwatch.GetTimestamp() : GC.GetTotalAllocatedBytes(true);
                if (acknowledged)
                {
                    for (; accepted < count; accepted++)
                        await rpc.AcknowledgeAsync(id, accepted).ConfigureAwait(false);
                }
                else
                {
                    for (; accepted < count; accepted++)
                        await rpc.NotifyAsync(id, accepted).ConfigureAwait(false);
                }
                var logical = timed ? Stopwatch.GetTimestamp() : GC.GetTotalAllocatedBytes(true);
                WaitUntil(drained);
                var end = timed ? cpu!.TotalProcessorTime.Ticks - cpuStart : GC.GetTotalAllocatedBytes(true);

                Send(output, Command.End);
                if (ReceiveInt(input) != id)
                    throw new InvalidOperationException("OneWay receipt belongs to another window.");
                var received = ReceiveInt(input);
                var completed = ReceiveInt(input);
                if (received != accepted || completed != accepted)
                    throw new InvalidOperationException("OneWay peer counts differ from accepted calls.");
                // Each side sends only its own elapsed time and ticks per second, never a clock origin.
                object local = timed ? new Timing(logical - start, Stopwatch.Frequency, end) : new Side(start, logical, end);
                object peer = timed
                    ? new Timing(ReceiveInt(input), ReceiveInt(input), ReceiveInt(input))
                    : new Side(ReceiveInt(input), ReceiveInt(input), ReceiveInt(input));
                var kind = id == 0 ? "warmup" : count == 0 ? "control" : "rpc";
                windows.Add(acknowledged
                    ? new AckSample(id, kind, accepted, received, completed, true, local, peer)
                    : new Sample(id, kind, accepted, received, completed, true, local, peer));
            }

            Send(output, Command.Stop);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException("OneWay peer failed: " + await diagnostics.ConfigureAwait(false));
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(file, new
            {
                schemaVersion = 1,
                featureProfile = args[0],
                ackWitness = acknowledged ? "pending-until-handler-release" : null,
                mode,
                runtimePatch = Environment.Version.ToString(),
                jit = RuntimeFeature.IsDynamicCodeCompiled,
                configuration = "Release",
                transport = "tcp-loopback-two-process",
                shape = acknowledged ? "generated-ack-int32-int32" : "generated-oneway-int32-int32",
                runtimeProfile = "Balanced",
                clientIssuers = 1,
                clientPid = Environment.ProcessId,
                serverPid = process.Id,
                physicalSession = observed.PhysicalSessionId,
                serverPhysicalSession = serverSession,
                windows
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }).ConfigureAwait(false);
        }
#endif
    }

    private static async Task RunServerAsync(int[] counts, bool timed)
    {
        using var cpu = timed ? Process.GetCurrentProcess() : null;
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var service = new Counter();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        builder.ReplaceService<IRpcOneWayFeatureProbe>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync().ConfigureAwait(false);
        SendInt(output, port);
        if (input.ReadByte() != (int)Command.Prepare)
            throw new InvalidOperationException("Missing OneWay Prepare.");
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry ?? throw new InvalidOperationException("No registry.");
        var connection = registry.SnapshotActive().Single();
        var session = connection.Session;
        SendGuid(output, connection.VersionSessionIdentity);
        Func<bool> drained = () => registry.TryGetValue(session.Id, out var current) && ReferenceEquals(current, connection) &&
            connection.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls &&
            server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
            connection.ActiveCalls == 0 && connection.CallCancellations.Count == 0 &&
            connection.PreparedBindings.Snapshot().Users == 0 && session.QueuedSendBytes == 0 &&
            session.HasPendingSendPumpIdleWait;

        for (var id = 0; id < counts.Length; id++)
        {
            var command = input.ReadByte();
            if (id == 0 && !timed && command == (int)Command.Hold)
            {
                Ack(output);
                try
                {
                    WaitUntil(() => service.Held);
                    Ack(output);
                    if (input.ReadByte() != (int)Command.Release)
                        throw new InvalidOperationException("ACK witness was not released.");
                }
                finally { service.Release(); }
                command = input.ReadByte();
            }
            if (command != (int)Command.Begin || ReceiveInt(input) != id)
                throw new InvalidOperationException("Out-of-order OneWay Begin.");
            WaitUntil(drained);
            var window = service.Open(id, counts[id], timed);
            Func<bool> allCompleted = () =>
            {
                service.Check();
                return timed ? Volatile.Read(ref window.CompletedAt) != 0 :
                    Volatile.Read(ref window.Completed) == window.Seen.Length;
            };
            var cpuStart = cpu?.TotalProcessorTime.Ticks ?? 0;
            var start = timed ? Stopwatch.GetTimestamp() : GC.GetTotalAllocatedBytes(true);
            Ack(output);
            // An empty queue alone can precede receipt. Require business completion before physical drain.
            WaitUntil(allCompleted);
            // Stop on the final handler, not on polling wake-up or on the client's End command.
            var logical = timed ? Volatile.Read(ref window.CompletedAt) : GC.GetTotalAllocatedBytes(true);
            WaitUntil(drained);
            var end = timed ? cpu!.TotalProcessorTime.Ticks - cpuStart : GC.GetTotalAllocatedBytes(true);

            if (input.ReadByte() != (int)Command.End)
                throw new InvalidOperationException("Missing OneWay End.");
            service.Close(window);
            SendInt(output, id);
            SendInt(output, window.Received);
            SendInt(output, window.Completed);
            SendInt(output, timed ? logical - start : start);
            SendInt(output, timed ? Stopwatch.Frequency : logical);
            SendInt(output, end);
        }
        if (input.ReadByte() != (int)Command.Stop)
            throw new InvalidOperationException("Missing OneWay Stop.");
        await server.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        service.Check();
    }

    private sealed class Window(int id, int count, bool timed)
    {
        internal readonly int Id = id;
        internal readonly int[] Seen = new int[count];
        internal int Received;
        internal int Completed;
        internal readonly bool Timed = timed;
        internal long CompletedAt;
    }

    private sealed class Counter : IRpcOneWayFeatureProbe
    {
        private Window? _current;
        private int _invalid;

        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _held;
        internal bool Held => Volatile.Read(ref _held) != 0;
        internal void Release() => _release.TrySetResult();

        public ValueTask AcknowledgeAsync(int window, int sequence)
        {
            if (window != -1 || sequence != 0)
                return NotifyAsync(window, sequence);
            if (Interlocked.Exchange(ref _held, 1) != 0)
                throw new InvalidOperationException("Duplicate ACK witness.");
            return new ValueTask(_release.Task);
        }

        internal Window Open(int id, int count, bool timed)
        {
            Check();
            var window = new Window(id, count, timed);
            Volatile.Write(ref _current, window);
            return window;
        }

        public ValueTask NotifyAsync(int window, int sequence)
        {
            var current = Volatile.Read(ref _current);
            if (current is null || current.Id != window || (uint)sequence >= (uint)current.Seen.Length ||
                Interlocked.Exchange(ref current.Seen[sequence], 1) != 0)
            {
                Interlocked.Exchange(ref _invalid, 1);
                return ValueTask.CompletedTask;
            }
            Interlocked.Increment(ref current.Received);
            if (Interlocked.Increment(ref current.Completed) == current.Seen.Length && current.Timed)
                Volatile.Write(ref current.CompletedAt, Stopwatch.GetTimestamp());
            return ValueTask.CompletedTask;
        }

        internal void Check()
        {
            if (Volatile.Read(ref _invalid) != 0)
                throw new InvalidOperationException("Duplicate, stale or invalid OneWay sequence.");
        }

        internal void Close(Window window)
        {
            Volatile.Write(ref _current, null);
            Check();
            if (window.Received != window.Seen.Length || window.Completed != window.Seen.Length ||
                Array.IndexOf(window.Seen, 0) >= 0)
                throw new InvalidOperationException("Incomplete OneWay window.");
        }
    }

    private sealed record Side(long StartAllocatedBytes, long LogicalAllocatedBytes, long DrainedAllocatedBytes);
    private sealed record Timing(long ElapsedTicks, long Frequency, long CpuTicks);
    private sealed record AckSample(int Id, string Kind, int ClientAcknowledged, long RemoteReceived,
        long RemoteCompleted, bool SameSessionDrained, object Client, object Server);
    private sealed record Sample(int Id, string Kind, int LocalAccepted, long RemoteReceived,
        long RemoteCompleted, bool SameSessionDrained, object Client, object Server);
}
