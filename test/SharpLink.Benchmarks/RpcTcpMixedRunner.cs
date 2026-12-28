using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Client;
using SharpLink.Runtime;
using static SharpLink.Benchmarks.RpcFeaturePeer;

namespace SharpLink.Benchmarks;

internal static partial class RpcTcpMixedRunner
{
    private const string Entry = "--rpc-tcp-mixed";
    private static readonly string[] Modes = ["unary", "streaming", "mixed"];
    private static readonly int[] Connections = [1, 4];
    private static readonly int[] Concurrencies = [16, 32, 64];

    private sealed record Cell(int Connections, int Concurrency, string Mode, int WarmupMs, int DurationMs, bool Smoke);

    internal static async Task RunAsync(string[] args)
    {
        if (args is ["peer", "server"])
        {
            await ServeAsync().ConfigureAwait(false);
            return;
        }

        foreach (var cell in Parse(args))
        {
            var report = await RunCellAsync(cell).ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(report));
        }
    }

    private static IEnumerable<Cell> Parse(string[] args)
    {
        var matrix = false;
        var smoke = false;
        var connections = 1;
        var concurrency = 16;
        var mode = "mixed";
        var durationMs = 10_000;
        var warmupMs = 1_000;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (!seen.Add(option))
                throw new ArgumentException($"Duplicate option {option}.");
            if (option == "--matrix") { matrix = true; continue; }
            if (option == "--smoke") { smoke = true; continue; }
            if (++i == args.Length)
                throw new ArgumentException($"Missing value for {option}.");
            var value = args[i];
            switch (option)
            {
                case "--mode": mode = value; break;
                case "--connections": connections = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "--concurrency": concurrency = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "--duration-ms": durationMs = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "--warmup-ms": warmupMs = int.Parse(value, CultureInfo.InvariantCulture); break;
                default: throw new ArgumentException($"Unknown option {option}.");
            }
        }

        if (!Modes.Contains(mode) || !Connections.Contains(connections) || !Concurrencies.Contains(concurrency) ||
            durationMs is < 1 or > 3_600_000 || warmupMs is < 1 or > 3_600_000 ||
            (matrix && seen.Overlaps(["--mode", "--connections", "--concurrency"])) ||
            (smoke && seen.Overlaps(["--duration-ms", "--warmup-ms"])))
            throw new ArgumentException("Choose --matrix or a 1/4 connection, c16/32/64 unary/streaming/mixed cell. " +
                "Choose --smoke or positive warmup and duration in milliseconds up to one hour each.");

        Cell Create(int n, int c, string m) => new(n, c, m, smoke ? 0 : warmupMs, smoke ? 0 : durationMs, smoke);
        if (!matrix)
        {
            yield return Create(connections, concurrency, mode);
            yield break;
        }
        foreach (var n in Connections)
            foreach (var c in Concurrencies)
                foreach (var m in Modes)
                    yield return Create(n, c, m);
    }

    private static async Task<object> RunCellAsync(Cell cell)
    {
        var start = CreatePeerStart(Entry, "server");
        start.RedirectStandardError = false;
        using var peer = Process.Start(start) ?? throw new InvalidOperationException("TCP server failed to start.");
        // A variable-duration cell can exceed the fixed limit of the short feature probes.
        // Closing the peer also releases synchronous reads on its control pipe.
        using var deadline = new CancellationTokenSource(cell.DurationMs + cell.WarmupMs + 45_000);
        using var stop = deadline.Token.Register(() => Kill(peer));
        try
        {
            var report = await ClientAsync(cell, peer, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            await peer.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            if (peer.ExitCode != 0)
                throw new InvalidOperationException($"TCP server exited with status {peer.ExitCode}.");
            return report;
        }
        catch (Exception error) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"TCP cell timed out: {cell}", error);
        }
        finally
        {
            Kill(peer);
            await peer.WaitForExitAsync().WaitAsync(PeerWatchdog).ConfigureAwait(false);
        }

        static void Kill(Process process)
        {
            if (process.HasExited)
                return;
            try { process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
        }
    }

    private static async Task<object> ClientAsync(Cell cell, Process peer, CancellationToken cancellationToken)
    {
        using var input = peer.StandardOutput.BaseStream;
        using var output = peer.StandardInput.BaseStream;
        var port = checked((int)ReceiveInt(input));
        if (ReceiveInt(input) != peer.Id)
            throw new InvalidOperationException("Unexpected TCP server process.");

        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromHours(3), TimeSpan.FromHours(6))
            .UseConnectionPool(pool => pool.MinConnections = pool.MaxConnections = cell.Connections)
            .DisableRequestTimeout().Build();
        await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcTcpMixed>(client, cancellationToken,
            balancePreparedEndpoints: cell.Connections > 1).ConfigureAwait(false);
        var sessions = Capture(client, cell.Connections);
        var inspector = (ISharpLinkClientDrainInspector)client;
        void Drain()
        {
            WaitUntil(() => client.ReadyConnectionCount == cell.Connections &&
                inspector.ActiveCallCount == 0 && inspector.ActiveStreamCount == 0 &&
                sessions.Values.All(c => c.CanAcceptCalls && c.ActiveCallCount == 0 &&
                    c.CallAdmissionReservationCount == 0 && c.PendingCalls.ActiveCount == 0 && Idle(c.Session)));
            var current = Capture(client, cell.Connections);
            if (sessions.Any(pair => !ReferenceEquals(current[pair.Key], pair.Value)))
                throw new InvalidOperationException("The original client connection was replaced.");
        }

        Send(output, Command.Prepare);
        SendInt(output, cell.Connections);
        foreach (var id in sessions.Keys)
            SendGuid(output, id);
        ExpectAck(input);

        using var process = Process.GetCurrentProcess();
        var window = new Window(cell);
        var warm = await window.RunAsync(rpc, process, warmup: true, cancellationToken).ConfigureAwait(false);
        Drain();
        var (warmUnary, warmStreaming) = window.Summarize(warm.ElapsedMs);
        window.Reset();
        Send(output, Command.Begin);
        SendInt(output, warmUnary?.Succeeded ?? 0);
        SendInt(output, warmStreaming?.Succeeded ?? 0);
        ExpectAck(input);

        var local = await window.RunAsync(rpc, process, warmup: false, cancellationToken).ConfigureAwait(false);
        Send(output, Command.End);
        Drain();
        var length = ReceiveInt(input);
        if (length is < 1 or > 65_536)
            throw new IOException("Invalid TCP peer report length.");
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        var remote = JsonSerializer.Deserialize<PeerReport>(bytes) ?? throw new IOException("No TCP server report.");
        var (unary, streaming) = window.Summarize(local.ElapsedMs);
        var completed = (unary?.Succeeded ?? 0) + (streaming?.Succeeded ?? 0);
        if (remote.Traffic.Length != cell.Connections ||
            !sessions.Keys.ToHashSet().SetEquals(remote.Traffic.Select(t => t.Session)) ||
            remote.Traffic.Any(t => t.Unary + t.Streaming == 0) ||
            remote.Traffic.Sum(t => t.Unary) != (unary?.Succeeded ?? 0) ||
            remote.Traffic.Sum(t => t.Streaming) != (streaming?.Succeeded ?? 0))
            throw new InvalidOperationException("TCP server handler totals or physical sessions disagree with the client.");
        Drain();
        Send(output, Command.Stop);
        ExpectAck(input);
        return new
        {
            Schema = "rpc-tcp-mixed-v1",
            Cell = cell,
            Runtime = Environment.Version.ToString(),
            Environment.ProcessorCount,
            GCSettings.IsServerGC,
            ClientPid = Environment.ProcessId,
            ServerPid = peer.Id,
            Port = port,
            Client = local,
            Server = remote.Usage,
            remote.Traffic,
            Drained = true,
            Succeeded = completed,
            CallsPerSecond = completed * 1000d / local.ElapsedMs,
            ClientBytesPerCall = (double)local.AllocatedBytes / completed,
            ServerBytesPerCall = (double)remote.Usage.AllocatedBytes / completed,
            StreamItemsPerCall = RpcTcpMixedService.StreamLength,
            StreamItemsPerSecond = (streaming?.CallsPerSecond ?? 0) * RpcTcpMixedService.StreamLength,
            Unary = unary,
            Streaming = streaming
        };
    }

    private static Dictionary<Guid, ClientConnection> Capture(SharpLinkClient client, int expected)
    {
        var sessions = new Dictionary<Guid, ClientConnection>();
        foreach (var selector in client.GetVersionConnections())
        {
            if (selector.ObservedSession is not { } physical || physical.PhysicalSessionId == Guid.Empty ||
                !selector.TryGetConnection(out var connection) || !connection.Session.IsPlainTcp ||
                !sessions.TryAdd(physical.PhysicalSessionId, connection))
                throw new InvalidOperationException("Expected distinct prepared TCP connections.");
        }
        if (sessions.Count != expected)
            throw new InvalidOperationException($"Expected {expected} TCP connections, found {sessions.Count}.");
        return sessions;
    }

    private static bool Idle(RpcSession session) => session.CanAcceptCalls && session.QueuedSendBytes == 0 &&
        session.HasPendingSendPumpIdleWait && session.StreamManager.ActiveStreamCount == 0 &&
        session.StreamManager.DroppedStreamFrames == 0;
}
