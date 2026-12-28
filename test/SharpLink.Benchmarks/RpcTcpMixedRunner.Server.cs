using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Server;
using static SharpLink.Benchmarks.RpcFeaturePeer;

namespace SharpLink.Benchmarks;

internal static partial class RpcTcpMixedRunner
{
    private sealed record Traffic(Guid Session, long Unary, long Streaming);
    private sealed record PeerReport(Usage Usage, Traffic[] Traffic);

    private static async Task ServeAsync()
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var service = new RpcTcpMixedService();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromHours(3), TimeSpan.FromHours(6))
            .ReplaceService<IRpcTcpMixed>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync().ConfigureAwait(false);
        SendInt(output, port);
        SendInt(output, Environment.ProcessId);

        void Expect(Command command)
        {
            if (input.ReadByte() != (int)command)
                throw new IOException($"Expected TCP peer command {command}.");
        }

        Expect(Command.Prepare);
        var count = checked((int)ReceiveInt(input));
        if (!Connections.Contains(count))
            throw new IOException("Invalid TCP connection count.");
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry",
            BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(server) as ServerConnectionRegistry
            ?? throw new InvalidOperationException("Server registry unavailable.");
        var connections = registry.SnapshotActive();
        var ids = connections.Select(c => c.VersionSessionIdentity).ToArray();
        var remaining = ids.ToHashSet();
        if (connections.Length != count || remaining.Contains(Guid.Empty) ||
            connections.Any(c => !c.Session.IsPlainTcp))
            throw new InvalidOperationException("Wrong server TCP topology.");
        for (var i = 0; i < count; i++)
        {
            if (!remaining.Remove(ReceiveGuid(input)))
                throw new InvalidOperationException("The client and server prepared different sessions.");
            service.Register(connections[i].Session.Id);
        }

        bool Drained()
        {
            if (registry.Count != count || server.ActiveCallCountForDiagnostics != 0 ||
                server.PendingCallAdmissionsForDiagnostics != 0)
                return false;
            for (var i = 0; i < count; i++)
            {
                var c = connections[i];
                if (!registry.TryGetValue(c.Session.Id, out var active) || !ReferenceEquals(active, c) ||
                    c.VersionSessionIdentity != ids[i] || c.LifecycleState != ServerConnectionLifecycleState.Ready ||
                    c.ActiveCalls != 0 || c.CallCancellations.Count != 0 || c.PreparedBindings.Snapshot().Users != 0 ||
                    !Idle(c.Session))
                    return false;
            }
            return true;
        }

        Traffic[] CaptureTraffic() => connections.Select(c =>
        {
            var totals = service.ForSession(c.Session.Id);
            return new Traffic(c.VersionSessionIdentity, Volatile.Read(ref totals.Unary), Volatile.Read(ref totals.Streams));
        }).ToArray();

        WaitUntil(Drained);
        Ack(output);
        Expect(Command.Begin);
        var unary = ReceiveInt(input);
        var streaming = ReceiveInt(input);
        WaitUntil(Drained);
        var warm = CaptureTraffic();
        if (warm.Sum(t => t.Unary) != unary || warm.Sum(t => t.Streaming) != streaming)
            throw new InvalidOperationException("TCP warmup did not reach the server exactly once per call.");

        using var process = Process.GetCurrentProcess();
        _ = Snapshot.Read(process);
        var start = Snapshot.Read(process);
        Ack(output);
        Expect(Command.End);
        WaitUntil(Drained);
        var usage = Snapshot.Read(process).Since(start);
        var end = CaptureTraffic();
        var measured = end.Select((t, i) =>
            new Traffic(t.Session, t.Unary - warm[i].Unary, t.Streaming - warm[i].Streaming)).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new PeerReport(usage, measured));
        SendInt(output, bytes.Length);
        output.Write(bytes);
        output.Flush();

        Expect(Command.Stop);
        WaitUntil(Drained);
        if (!end.SequenceEqual(CaptureTraffic()))
            throw new InvalidOperationException("Late calls arrived after server drain.");
        Ack(output);
        await server.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }
}
