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

internal static class RpcOneWayAllocationRunner
{
    // One client issuer. The transport and the server may have many calls in flight.
    private static readonly int[] s_counts = [512, 0, 128, 512, 0, 512, 128];
    private const string Profile = "tcp-oneway-plain";

    internal static async Task RunAsync(string[] args)
    {
        if (args is ["peer", "allocation"])
        {
            await RunServerAsync().ConfigureAwait(false);
            return;
        }
        if (args is not [Profile, var path] || Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new ArgumentException("Expected tcp-oneway-plain and an output path on .NET 10 JIT.");
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Build Release before sampling allocations.");
#else
        using var process = Process.Start(CreatePeerStart("--rpc-feature-oneway-allocation", "allocation"))
            ?? throw new InvalidOperationException("Cannot start OneWay server process.");
        await RunWithPeerAsync(process, PeerWatchdog, RunClientAsync).ConfigureAwait(false);

        async Task RunClientAsync(CancellationTokenSource deadline)
        {
            using var input = process.StandardOutput.BaseStream;
            using var output = process.StandardInput.BaseStream;
            var diagnostics = process.StandardError.ReadToEndAsync();
            var port = checked((int)ReceiveInt(input));
            await using var client = (SharpLinkClient)SharpClientBuilder.Create()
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

            var windows = new List<Sample>(s_counts.Length);
            for (var id = 0; id < s_counts.Length; id++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                deadline.CancelAfter(PeerWatchdog);
                var count = s_counts[id];
                WaitUntil(drained);
                Send(output, Command.Begin);
                SendInt(output, id);
                ExpectAck(input);

                // No delayed handler, per-call timer, task conversion or per-RPC peer handshake.
                var accepted = 0;
                var start = GC.GetTotalAllocatedBytes(true);
                for (; accepted < count; accepted++)
                    await rpc.NotifyAsync(id, accepted).ConfigureAwait(false);
                var logical = GC.GetTotalAllocatedBytes(true);
                WaitUntil(drained);
                var end = GC.GetTotalAllocatedBytes(true);

                Send(output, Command.End);
                if (ReceiveInt(input) != id)
                    throw new InvalidOperationException("OneWay receipt belongs to another window.");
                var received = ReceiveInt(input);
                var completed = ReceiveInt(input);
                if (received != accepted || completed != accepted)
                    throw new InvalidOperationException("OneWay peer counts differ from accepted calls.");
                var peer = new Side(ReceiveInt(input), ReceiveInt(input), ReceiveInt(input));
                windows.Add(new(id, id == 0 ? "warmup" : count == 0 ? "control" : "rpc",
                    accepted, received, completed, true, new(start, logical, end), peer));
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
                featureProfile = Profile,
                mode = "allocation",
                runtimePatch = Environment.Version.ToString(),
                jit = RuntimeFeature.IsDynamicCodeCompiled,
                configuration = "Release",
                transport = "tcp-loopback-two-process",
                shape = "generated-oneway-int32-int32",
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

    private static async Task RunServerAsync()
    {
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

        for (var id = 0; id < s_counts.Length; id++)
        {
            if (input.ReadByte() != (int)Command.Begin || ReceiveInt(input) != id)
                throw new InvalidOperationException("Out-of-order OneWay Begin.");
            WaitUntil(drained);
            var window = service.Open(id, s_counts[id]);
            Func<bool> allCompleted = () =>
            {
                service.Check();
                return Volatile.Read(ref window.Completed) == window.Seen.Length;
            };
            var start = GC.GetTotalAllocatedBytes(true);
            Ack(output);
            // An empty queue alone can precede receipt. Require business completion before physical drain.
            WaitUntil(allCompleted);
            var logical = GC.GetTotalAllocatedBytes(true);
            WaitUntil(drained);
            var end = GC.GetTotalAllocatedBytes(true);

            if (input.ReadByte() != (int)Command.End)
                throw new InvalidOperationException("Missing OneWay End.");
            service.Close(window);
            SendInt(output, id);
            SendInt(output, window.Received);
            SendInt(output, window.Completed);
            SendInt(output, start);
            SendInt(output, logical);
            SendInt(output, end);
        }
        if (input.ReadByte() != (int)Command.Stop)
            throw new InvalidOperationException("Missing OneWay Stop.");
        await server.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        service.Check();
    }

    private sealed class Window(int id, int count)
    {
        internal readonly int Id = id;
        internal readonly int[] Seen = new int[count];
        internal int Received;
        internal int Completed;
    }

    private sealed class Counter : IRpcOneWayFeatureProbe
    {
        private Window? _current;
        private int _invalid;

        internal Window Open(int id, int count)
        {
            Check();
            var window = new Window(id, count);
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
            Interlocked.Increment(ref current.Completed);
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
    private sealed record Sample(int Id, string Kind, int LocalAccepted, long RemoteReceived,
        long RemoteCompleted, bool SameSessionDrained, Side Client, Side Server);
}
