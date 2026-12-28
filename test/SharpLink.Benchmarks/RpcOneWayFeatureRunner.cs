using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IRpcOneWayFeatureProbe : IService
{
    [Oneway, NonCancellable]
    ValueTask NotifyAsync(int window, int sequence);

    [NonCancellable]
    ValueTask AcknowledgeAsync(int window, int sequence);
}

[RpcService]
public sealed class RpcOneWayFeatureProbe : IRpcOneWayFeatureProbe
{
    private OneWayWindow _window = new(0, 2);
    private int _invalid;

    internal OneWayWindow Current => Volatile.Read(ref _window);
    internal bool Invalid => Volatile.Read(ref _invalid) != 0;

    internal void StartMeasuredWindow()
        => Volatile.Write(ref _window, new OneWayWindow(1, 4, holdLast: true));

    public ValueTask AcknowledgeAsync(int window, int sequence) => NotifyAsync(window, sequence);

    public ValueTask NotifyAsync(int window, int sequence)
    {
        var current = Current;
        if (!current.TryReceive(window, sequence))
        {
            Interlocked.Exchange(ref _invalid, 1);
            return ValueTask.CompletedTask;
        }
        return current.FinishAsync(sequence);
    }
}

// This is a bounded correctness witness, not a timed or allocation sample.
internal sealed class OneWayWindow(int id, int count, bool holdLast = false)
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _seen;
    private int _completed;

    internal int Id => id;
    internal int Count => count;
    internal int Received => System.Numerics.BitOperations.PopCount((uint)Volatile.Read(ref _seen));
    internal int Completed => Volatile.Read(ref _completed);
    internal bool Complete => Received == count && Completed == count;

    internal bool TryReceive(int window, int sequence)
    {
        if (window != id || (uint)sequence >= (uint)count)
            return false;
        var bit = 1 << sequence;
        return (Interlocked.Or(ref _seen, bit) & bit) == 0;
    }

    internal async ValueTask FinishAsync(int sequence)
    {
        if (holdLast && sequence == count - 1)
            await _release.Task.ConfigureAwait(false);
        Interlocked.Increment(ref _completed);
    }

    internal void Release() => _release.TrySetResult();
}

internal static class RpcOneWayFeatureRunner
{
    internal static async Task RunAsync(string[] args)
    {
        if (args is not [var path])
            throw new ArgumentException("Expected the output path for the OneWay functional report.");

        // Exercise the same observer without sending invalid traffic.
        var negative = new OneWayWindow(1, 4);
        if (!negative.TryReceive(1, 0) || !negative.TryReceive(1, 1) || !negative.TryReceive(1, 3) ||
            negative.TryReceive(1, 1) || negative.TryReceive(0, 2) || negative.TryReceive(1, 4) ||
            negative.Received != 3 || negative.Complete)
            throw new InvalidOperationException("OneWay duplicate, late or missing ID escaped detection.");

        var service = new RpcOneWayFeatureProbe();
        var sb = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        sb.ReplaceService<IRpcOneWayFeatureProbe>(service);
        var port = ((IPEndPoint)sb.Transport!.LocalEndPoint!).Port;
        var cb = SharpLinkClientBuilder.Create().UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        cb.DisableRequestTimeout();

        await using var server = (SharpLinkServer)sb.Build();
        await using var client = (SharpLinkClient)cb.Build();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.StartAsync(startup.Token).ConfigureAwait(false);
        await client.ConnectAsync(startup.Token).ConfigureAwait(false);
        var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcOneWayFeatureProbe>(client, startup.Token)
            .ConfigureAwait(false);
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var clientConnection) || selector.ObservedSession is not { } observed)
            throw new InvalidOperationException("No original OneWay Session.");
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry ?? throw new InvalidOperationException("No server connection registry.");
        var serverConnection = registry.SnapshotActive().Single();
        if (observed.PhysicalSessionId == Guid.Empty || observed.PhysicalSessionId != serverConnection.VersionSessionIdentity)
            throw new InvalidOperationException("OneWay endpoints disagree on the original Session.");

        var warmup = await ExerciseAsync(service.Current, false).ConfigureAwait(false);
        service.StartMeasuredWindow();
        var sample = await ExerciseAsync(service.Current, true).ConfigureAwait(false);
        await using var report = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(report, new
        {
            profile = "tcp-oneway-plain",
            mode = "functional",
            performanceDecision = "not-assessed",
            session = observed.PhysicalSessionId,
            warmup,
            sample
        }).ConfigureAwait(false);

        async Task<object> ExerciseAsync(OneWayWindow window, bool hold)
        {
            var accepted = 0;
            var completedBeforeRelease = -1;
            try
            {
                for (var sequence = 0; sequence < window.Count; sequence++)
                {
                    // Without a deadline this observes local queue acceptance, not transport flush or a peer ACK.
                    // Bound the fixture wait only: an erroneous wait for peer completion must still reach finally.
                    await rpc.NotifyAsync(window.Id, sequence).AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    accepted++;
                }

                if (hold)
                {
                    await UntilAsync(() => window.Received == accepted && window.Completed == accepted - 1 &&
                        ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0,
                        "The last handler was not independently held after local acceptance.").ConfigureAwait(false);
                    completedBeforeRelease = window.Completed;
                    if (window.Complete || Drained())
                        throw new InvalidOperationException("Local completion incorrectly satisfied remote drain.");
                }
            }
            finally
            {
                window.Release();
            }

            await UntilAsync(() => window.Complete, "Missing OneWay business completion.").ConfigureAwait(false);
            await UntilAsync(Drained, "OneWay original Session did not drain.").ConfigureAwait(false);
            return new
            {
                window.Id,
                localAccepted = accepted,
                remoteReceived = window.Received,
                remoteCompleted = window.Completed,
                completedBeforeRelease,
                sameSessionDrained = true
            };
        }

        bool Drained() => ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
            clientConnection.ActiveCallCount == 0 && clientConnection.CallAdmissionReservationCount == 0 &&
            clientConnection.Session.QueuedSendBytes == 0 && clientConnection.Session.HasPendingSendPumpIdleWait &&
            server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
            serverConnection.ActiveCalls == 0 && serverConnection.CallCancellations.Count == 0 &&
            serverConnection.PreparedBindings.Snapshot().Users == 0 &&
            serverConnection.Session.QueuedSendBytes == 0 && serverConnection.Session.HasPendingSendPumpIdleWait;

        async Task UntilAsync(Func<bool> ready, string reason)
        {
            var start = Stopwatch.GetTimestamp();
            while (true)
            {
                if (service.Invalid || client.ReadyConnectionCount != 1 || !clientConnection.CanAcceptCalls ||
                    !selector.TryGetConnection(out var current) || !ReferenceEquals(current, clientConnection) ||
                    !registry.TryGetValue(serverConnection.Session.Id, out var peer) ||
                    !ReferenceEquals(peer, serverConnection) || !serverConnection.Session.CanAcceptCalls)
                    throw new InvalidOperationException("OneWay window IDs were invalid or the original Session changed.");
                if (ready())
                    return;
                if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
                    throw new TimeoutException(reason);
                await Task.Delay(1).ConfigureAwait(false);
            }
        }
    }
}
