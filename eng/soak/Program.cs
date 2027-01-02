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
    private TaskCompletionSource<int>? _unsubscribed;
    internal readonly TaskCompletionSource CallbackEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource ReleaseCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task<int> ExpectUnsubscribe()
    {
        var expected = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _unsubscribed, expected, null) != null)
            throw new Exception("Previous subscription is still active.");
        return expected.Task;
    }

    /// <inheritdoc />
    public async ValueTask<int> Echo(int id, CancellationToken token)
    {
        if (id == int.MinValue)
        {
            if (!CallbackEntered.TrySetResult()) throw new Exception("Duplicate drain callback.");
            await ReleaseCallback.Task.WaitAsync(token);
        }
        return id;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<int> Transform(IAsyncEnumerable<int> input,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var item in input.WithCancellation(token)) yield return ~item;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<int> Watch(int first, [EnumeratorCancellation] CancellationToken token)
    {
        var completion = Volatile.Read(ref _unsubscribed) ?? throw new Exception("Unexpected watch.");
        try
        {
            yield return first;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _unsubscribed, null, completion) != completion)
                throw new Exception("Duplicate subscription exit.");
            if (token.IsCancellationRequested) completion.SetResult(first);
            else completion.SetException(new Exception("Watch exited without cancellation."));
        }
    }
}

internal static class Program
{
    private static long _leases, _observations, _callbacks, _duplex, _unsubscribes;
    private static long _confirmedUnsubscribes, _callbackDrains;
    private static int _cycles, _sequence, _completedSessions;
    private static string? _last;

    public static async Task Main(string[] args)
    {
        var duration = TimeSpan.FromSeconds(int.Parse(args[0]));
        if (duration < TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(args));
        var output = Directory.CreateDirectory(args[1]).FullName;
        var checkpoints = Path.Combine(output, "checkpoints.jsonl");
        if (File.Exists(Path.Combine(output, "final.json"))) throw new IOException("Soak evidence already exists.");
        using (new FileStream(checkpoints, FileMode.CreateNew, FileAccess.Write)) { }
        var commit = Environment.GetEnvironmentVariable("GITHUB_SHA");
        var run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
        var attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT");
        using var meter = new MeterListener();
        meter.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter == SharpLinkTelemetry.Meter && instrument.Name == "rpc.active.leases")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>(static (_, delta, _, _) =>
        {
            Interlocked.Add(ref _leases, delta);
            Interlocked.Increment(ref _observations);
        });
        meter.Start();

        var before = Memory();
        Resources? firstIdle = null;
        Resources? checkpointPeak = null;
        var work = TimeSpan.Zero;
        var watch = new Stopwatch();
        var status = "Failed";
        var sessions = -1;
        NodeAdmissionSnapshot? serverAdmission = null, callerAdmission = null;
        string? serverState = null, callerState = null;
        string? failure = null;
        try
        {
            await using var server = SharpLinkNode.CreateBuilder().ListenTcp("in", IPAddress.Loopback, 0)
                .AllowAnonymous("in").Build();
            await server.StartAsync();
            var port = ((IPEndPoint)server.GetLocalEndPoint("in")!).Port;
            await using var caller = SharpLinkNode.CreateBuilder().DialTcp("out", "127.0.0.1", port)
                .AllowAnonymous("out").Build();
            var current = new Probe();
            await using var callback = await caller.CreateServiceAsync<ISoak>(current, Expose.On("out"));
            await caller.StartAsync();
            watch.Start();
            while (work < duration || _cycles < 2)
            {
                var slice = duration < TimeSpan.FromMinutes(2) ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(1);
                using var timeout = new CancellationTokenSource(slice + TimeSpan.FromSeconds(45));
                _last = $"plugin/session {_cycles + 1}";
                var next = new Probe();
                var (weak, start, end) = await Exercise(server, caller, callback, current, next, watch, slice, timeout.Token)
                    .WaitAsync(timeout.Token);
                current = next;
                _last = $"collectible context rc-plugin-{_cycles}";
                await Task.Delay(100, timeout.Token);
                for (var i = 0; weak.IsAlive && i < 20; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    await Task.Delay(100, timeout.Token);
                }
                if (weak.IsAlive) throw new Exception("Collectible plugin was retained.");
                while (server.RegisteredSessionCount != 0 || caller.RegisteredSessionCount != 0 ||
                       Interlocked.Read(ref _leases) != 0)
                {
                    _last = $"cycle {_cycles + 1}, sessions {server.RegisteredSessionCount}/{caller.RegisteredSessionCount}, leases {Interlocked.Read(ref _leases)}";
                    await Task.Delay(50, timeout.Token);
                }
                _last = $"admission cycle {_cycles + 1}, server {server.AdmissionSnapshot}, caller {caller.AdmissionSnapshot}";
                var inbound = server.AdmissionSnapshot;
                var outbound = caller.AdmissionSnapshot;
                if (inbound != default || outbound != default) throw new Exception("Admission did not return to baseline.");
                var memory = Memory();
                timeout.Token.ThrowIfCancellationRequested();
                firstIdle ??= memory;
                checkpointPeak = checkpointPeak?.Max(memory) ?? memory;
                work += end - start;
                var elapsed = watch.Elapsed;
                _last = null;
                _cycles++;
                File.AppendAllText(checkpoints, JsonSerializer.Serialize(new
                {
                    commit,
                    run,
                    attempt,
                    pid = Environment.ProcessId,
                    seconds = elapsed.TotalSeconds,
                    workStartTicks = start.Ticks,
                    workEndTicks = end.Ticks,
                    workSeconds = work.TotalSeconds,
                    overheadSeconds = (elapsed - work).TotalSeconds,
                    cycles = _cycles,
                    callbacks = _callbacks,
                    callbackDrains = _callbackDrains,
                    confirmedUnsubscribes = _confirmedUnsubscribes,
                    duplex = _duplex,
                    sessions = server.RegisteredSessionCount + caller.RegisteredSessionCount,
                    completedSessions = _completedSessions,
                    leases = Interlocked.Read(ref _leases),
                    serverAdmission = inbound,
                    callerAdmission = outbound,
                    collectibleAlive = weak.IsAlive,
                    memory
                }) + "\n");
            }
            watch.Stop();
            _last = $"callback {callback.RegistrationId}, revision {callback.Revision}";
            await callback.DisposeAsync();
            _last = "caller stop";
            await caller.StopAsync(TimeSpan.FromSeconds(15));
            _last = "server stop";
            await server.StopAsync(TimeSpan.FromSeconds(15));
            _last = "caller disposal";
            await caller.DisposeAsync();
            _last = "server disposal";
            await server.DisposeAsync();
            await Task.Delay(500);
            sessions = server.RegisteredSessionCount + caller.RegisteredSessionCount;
            serverAdmission = server.AdmissionSnapshot;
            callerAdmission = caller.AdmissionSnapshot;
            serverState = server.State.ToString();
            callerState = caller.State.ToString();
            if (sessions != 0 || _completedSessions != 2 * _cycles || _leases != 0 || _observations == 0 ||
                _callbackDrains != _cycles || _unsubscribes != _confirmedUnsubscribes ||
                _callbacks != _duplex || _duplex != _unsubscribes ||
                serverAdmission != default(NodeAdmissionSnapshot) || callerAdmission != default(NodeAdmissionSnapshot) ||
                server.State != NodeState.Stopped || caller.State != NodeState.Stopped)
            {
                _last = $"server {serverState} {serverAdmission}, caller {callerState} {callerAdmission}, " +
                    $"sessions {sessions}, leases {_leases}, drained callbacks {_callbackDrains}/{_cycles}, " +
                    $"unsubscribed {_confirmedUnsubscribes}/{_unsubscribes}";
                throw new Exception("Stop did not reach the idle resource baseline.");
            }
            _last = null;
            status = "Passed";
        }
        catch (Exception error)
        {
            status = "Failed";
            failure = error.ToString();
            _last ??= failure;
            throw;
        }
        finally
        {
            watch.Stop();
            var after = Memory();
            var report = new
            {
                mode = "single-process",
                commit,
                run,
                attempt,
                pid = Environment.ProcessId,
                seconds = watch.Elapsed.TotalSeconds,
                workSeconds = work.TotalSeconds,
                overheadSeconds = (watch.Elapsed - work).TotalSeconds,
                status,
                cycles = _cycles,
                rotations = _cycles,
                disconnects = _cycles,
                callbacks = _callbacks,
                callbackDrains = _callbackDrains,
                unsubscribes = _unsubscribes,
                confirmedUnsubscribes = _confirmedUnsubscribes,
                leaseObservations = _observations,
                failure,
                duplex = _duplex,
                errors = status == "Passed" ? 0 : 1,
                leases = _leases,
                sessions,
                completedSessions = _completedSessions,
                serverAdmission,
                callerAdmission,
                serverState,
                callerState,
                lastUnreleased = _last,
                before,
                firstIdle,
                checkpointPeak,
                after,
                afterMinusBefore = after.Minus(before),
                afterMinusFirstIdle = firstIdle is { } idle ? after.Minus(idle) : (Resources?)null,
                afterMinusPeak = checkpointPeak is { } peak ? after.Minus(peak) : (Resources?)null
            };
            File.WriteAllText(Path.Combine(output, "final.json"), JsonSerializer.Serialize(report));
        }
    }

    private readonly record struct Resources(long managed, long rss, int handles, int threads)
    {
        internal Resources Max(Resources other) => new(Math.Max(managed, other.managed), Math.Max(rss, other.rss),
            Math.Max(handles, other.handles), Math.Max(threads, other.threads));

        internal Resources Minus(Resources other) => new(managed - other.managed, rss - other.rss,
            handles - other.handles, threads - other.threads);
    }

    private static Resources Memory()
    {
        var managed = GC.GetTotalMemory(true);
        using var process = Process.GetCurrentProcess();
        return new Resources(managed, process.WorkingSet64, process.HandleCount, process.Threads.Count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference, TimeSpan, TimeSpan)> Exercise(SharpLinkNode server, SharpLinkNode caller,
        RpcService<ISoak> registration, Probe current, Probe replacement, Stopwatch watch, TimeSpan slice,
        CancellationToken token)
    {
        var context = new AssemblyLoadContext("rc-plugin-" + _cycles, isCollectible: true);
        var weak = new WeakReference(context);
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(Probe).Assembly.Location);
            await using var service = await server.CreateServiceAsync(assembly, Expose.On("in"), token);
            await using var peer = await caller.OpenSessionAsync("out", token);
            while (server.RegisteredSessionCount == 0) await Task.Delay(10, token);
            var forward = peer.GetProxy<ISoak>();
            var accepted = server.Peers.Sessions.Single();
            var reverse = accepted.GetProxy<ISoak>();
            // Count only complete mixed iterations, on the same clock as the idle checkpoints.
            var start = watch.Elapsed;
            TimeSpan end;
            while (true)
            {
                var id = checked(++_sequence);
                _last = $"session {peer.SessionId}, operation {id}";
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
                _last = $"session {peer.SessionId}, subscription {id}";
                var unsubscribed = current.ExpectUnsubscribe();
                var received = false;
                await foreach (var item in reverse.Watch(id, token))
                {
                    if (item != id) throw new Exception("Unexpected subscription item.");
                    received = true;
                    break;
                }
                if (!received) throw new Exception("Subscription ended before its first item.");
                _unsubscribes++;
                if (await unsubscribed.WaitAsync(token) != id) throw new Exception("Wrong subscription exited.");
                _confirmedUnsubscribes++;
                end = watch.Elapsed;
                if (end - start >= slice) break;
                await Task.Delay(10, token);
            }
            _last = $"session {peer.SessionId}, callback {registration.RegistrationId}, revision {registration.Revision}";
            await DrainCallback(reverse, registration, current, replacement, token);
            _last = $"physical sessions {peer.SessionId}/{accepted.SessionId}";
            // A closed session disappears from Peers before its cleanup tail finishes.
            peer.Abort();
            await Task.WhenAll(peer.Completion, accepted.Completion).WaitAsync(token);
            if (peer.State != PeerSessionState.Closed || accepted.State != PeerSessionState.Closed ||
                server.RegisteredSessionCount != 0 || caller.RegisteredSessionCount != 0)
                throw new Exception("A completed session is still registered.");
            _completedSessions += 2;
            return (weak, start, end);
        }
        finally
        {
            context.Unload();
        }
    }

    private static async Task DrainCallback(ISoak reverse, RpcService<ISoak> registration, Probe current,
        Probe replacement, CancellationToken token)
    {
        // Hold a real inbound callback across publication and verify both sides of the drain barrier.
        var pending = reverse.Echo(int.MinValue, token).AsTask();
        ChangeReceipt update;
        try
        {
            if (await Task.WhenAny(pending, current.CallbackEntered.Task).WaitAsync(token) == pending)
            {
                await pending;
                throw new Exception("Callback did not wait for retirement.");
            }
            update = await registration.ReplaceServiceAsync(replacement, registration.Revision, token);
            if (update.Retirement.WhenReleased.IsCompleted || update.Retirement.RemainingCalls < 1)
                throw new Exception("Callback lease was released during execution.");
        }
        finally
        {
            current.ReleaseCallback.TrySetResult();
        }
        if (await pending.WaitAsync(token) != int.MinValue) throw new Exception("Lost retiring callback.");
        await update.Retirement.WaitAsync(token);
        if (!update.Retirement.ReferencesReleased || update.Retirement.RemainingCalls != 0 ||
            update.Retirement.RemainingStreams != 0)
            throw new Exception("Retired callback generation still has active leases.");
        _callbackDrains++;
    }

    private static async IAsyncEnumerable<int> Inputs(int first)
    {
        await Task.Yield();
        for (var i = 0; i < 16; ++i) yield return first + i;
    }
}
