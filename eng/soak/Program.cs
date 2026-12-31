using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.RcSoak;

/// <summary>Round-trip and stream probes used from both ends of a physical connection.</summary>
[RpcContract]
public interface ISoak : IService
{
    /// <summary>Checks a unique delivery token.</summary>
    ValueTask<int> Echo(int id, CancellationToken token);
    /// <summary>Checks both sequence order and half-close.</summary>
    IAsyncEnumerable<int> Transform(IAsyncEnumerable<int> input, CancellationToken token);
    /// <summary>Stays open until unsubscribed by the caller.</summary>
    IAsyncEnumerable<int> Watch(int first, CancellationToken token);
}

/// <summary>Rotated through a fresh collectible assembly for every new session.</summary>
[RpcService]
public sealed class Probe : ISoak
{
    /// <inheritdoc />
    public ValueTask<int> Echo(int id, CancellationToken token) => new(id);

    /// <inheritdoc />
    public async IAsyncEnumerable<int> Transform(IAsyncEnumerable<int> input,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var item in input.WithCancellation(token)) yield return ~item;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<int> Watch(int first, [EnumeratorCancellation] CancellationToken token)
    {
        yield return first;
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }
}

internal static class Program
{
    private static long _leases, _observations, _callbacks, _duplex, _unsubscribes;
    private static int _cycles, _sequence;
    private static string? _last;

    public static async Task Main(string[] args)
    {
        var duration = TimeSpan.FromSeconds(int.Parse(args[0]));
        if (duration < TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(args));
        var output = Directory.CreateDirectory(args[1]).FullName;
        using var meter = new MeterListener();
        meter.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Name == "rpc.active.leases") listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>(static (_, delta, _, _) =>
        {
            Interlocked.Add(ref _leases, delta);
            Interlocked.Increment(ref _observations);
        });
        meter.Start();

        var before = Memory();
        var watch = new Stopwatch();
        var status = "Failed";
        var sessions = -1;
        try
        {
            await using var server = SharpLinkNode.CreateBuilder().ListenTcp("in", IPAddress.Loopback, 0)
                .AllowAnonymous("in").Build();
            await server.StartAsync();
            var port = ((IPEndPoint)server.GetLocalEndPoint("in")!).Port;
            await using var caller = SharpLinkNode.CreateBuilder().DialTcp("out", "127.0.0.1", port)
                .AllowAnonymous("out").Build();
            await using var callback = await caller.CreateServiceAsync<ISoak>(new Probe(), Expose.On("out"));
            await caller.StartAsync();
            watch.Start();
            while (watch.Elapsed < duration || _cycles < 2)
            {
                var slice = duration < TimeSpan.FromMinutes(2) ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(1);
                using var timeout = new CancellationTokenSource(slice + TimeSpan.FromSeconds(45));
                _last = $"plugin/session {_cycles + 1}";
                var weak = await Exercise(server, caller, slice, timeout.Token).WaitAsync(timeout.Token);
                await Task.Delay(100, timeout.Token);
                for (var i = 0; weak.IsAlive && i < 20; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    await Task.Delay(100, timeout.Token);
                }
                if (weak.IsAlive) throw new Exception("Collectible plugin was retained.");
                while (server.Peers.Sessions.Count != 0 || caller.Peers.Sessions.Count != 0 ||
                       Interlocked.Read(ref _leases) != 0)
                    await Task.Delay(50, timeout.Token);
                _last = null;
                _cycles++;
                File.AppendAllText(Path.Combine(output, "checkpoints.jsonl"), JsonSerializer.Serialize(new
                {
                    seconds = watch.Elapsed.TotalSeconds,
                    cycles = _cycles,
                    callbacks = _callbacks,
                    memory = Memory()
                }) + "\n");
            }
            watch.Stop();
            await callback.DisposeAsync();
            await caller.StopAsync(TimeSpan.FromSeconds(15));
            await server.StopAsync(TimeSpan.FromSeconds(15));
            sessions = server.Peers.Sessions.Count + caller.Peers.Sessions.Count;
            if (sessions != 0 || _leases != 0 || _observations == 0 ||
                server.State != NodeState.Stopped || caller.State != NodeState.Stopped)
                throw new Exception("Stop did not reach the idle resource baseline.");
            status = "Passed";
        }
        catch (Exception error)
        {
            status = "Failed";
            _last ??= error.ToString();
            throw;
        }
        finally
        {
            await Task.Delay(500);
            var report = new
            {
                mode = "single-process",
                commit = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                pid = Environment.ProcessId,
                seconds = watch.Elapsed.TotalSeconds,
                status,
                cycles = _cycles,
                rotations = _cycles,
                disconnects = _cycles,
                callbacks = _callbacks,
                unsubscribes = _unsubscribes,
                duplex = _duplex,
                errors = status == "Passed" ? 0 : 1,
                leases = _leases,
                sessions,
                lastUnreleased = _last,
                before,
                after = Memory()
            };
            File.WriteAllText(Path.Combine(output, "final.json"), JsonSerializer.Serialize(report));
        }
    }

    private static object Memory()
    {
        var managed = GC.GetTotalMemory(true);
        using var process = Process.GetCurrentProcess();
        return new { managed, rss = process.WorkingSet64, handles = process.HandleCount, threads = process.Threads.Count };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> Exercise(SharpLinkNode server, SharpLinkNode caller, TimeSpan slice,
        CancellationToken token)
    {
        var context = new AssemblyLoadContext("rc-plugin-" + _cycles, isCollectible: true);
        var weak = new WeakReference(context);
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(Probe).Assembly.Location);
            await using var service = await server.CreateServiceAsync(assembly, Expose.On("in"), token);
            await using var peer = await caller.OpenSessionAsync("out", token);
            while (server.Peers.Sessions.Count == 0) await Task.Delay(10, token);
            var forward = peer.GetProxy<ISoak>();
            var reverse = server.Peers.Sessions.Single().GetProxy<ISoak>();
            var timer = Stopwatch.StartNew();
            do
            {
                var id = ++_sequence;
                var response = forward.Echo(id, token);
                var callback = reverse.Echo(-id, token);
                if (await response != id || await callback != -id) throw new Exception("Wrong callback result.");
                _callbacks++;
                var next = id;
                await foreach (var output in forward.Transform(Inputs(id), token))
                {
                    if (output != ~next++) throw new Exception("Out-of-order stream.");
                }
                if (next != id + 16) throw new Exception("Dropped or duplicated stream items.");
                _duplex++;
                var received = false;
                await foreach (var item in reverse.Watch(id, token))
                {
                    if (item != id) throw new Exception("Unexpected subscription item.");
                    received = true;
                    break;
                }
                if (!received) throw new Exception("Subscription ended before its first item.");
                _unsubscribes++;
                await Task.Delay(10, token);
            } while (timer.Elapsed < slice);
            return weak;
        }
        finally
        {
            context.Unload();
        }
    }

    private static async IAsyncEnumerable<int> Inputs(int first)
    {
        await Task.Yield();
        for (var i = 0; i < 16; ++i) yield return first + i;
    }
}
