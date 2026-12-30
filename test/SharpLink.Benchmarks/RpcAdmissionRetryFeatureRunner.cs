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
using SharpLink.Abstractions;
using SharpLink.Abstractions.Capabilities;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IFeatureAdmissionRetry : IService
{
    [Idempotent]
    ValueTask<int> RunAsync(int key, CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
}

[RpcService]
public sealed class FeatureAdmissionRetryService : IFeatureAdmissionRetry
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);
    private Pair? _current;
    private int _entries;
    internal int Entries => Volatile.Read(ref _entries);

    internal sealed class Pair(int key, int expected)
    {
        internal readonly int Key = key;
        internal readonly int Expected = expected;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<int> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int HolderEntries, FollowerEntries, Unavailable, PositiveDeadlines;
    }

    internal Pair Arm(int key, int expected)
    {
        var pair = new Pair(key, expected);
        if (Interlocked.CompareExchange(ref _current, pair, null) is not null)
            throw new InvalidOperationException("Overlapping admission/retry pairs.");
        return pair;
    }

    internal void Disarm(Pair pair)
    {
        pair.Release.TrySetResult(-pair.Key);
        Interlocked.CompareExchange(ref _current, null, pair);
    }

    public ValueTask<int> RunAsync(int key, CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
    {
        Interlocked.Increment(ref _entries);
        var pair = Volatile.Read(ref _current) ?? throw new InvalidOperationException("Unarmed admission call.");
        if (!cancellationToken.CanBeCanceled || cancellationToken.IsCancellationRequested ||
            !call.Deadline.HasValue || call.Clock is not { } clock)
            throw new InvalidOperationException("Missing cooperative cancellation or product deadline.");
        var remaining = call.Deadline.GetRemaining(clock);
        if (remaining <= TimeSpan.Zero || remaining > Budget)
            throw new InvalidOperationException("Wrong product deadline at the server.");
        Interlocked.Increment(ref pair.PositiveDeadlines);
        if (key == -pair.Key)
        {
            if (Interlocked.Increment(ref pair.HolderEntries) != 1)
                throw new InvalidOperationException("Duplicate admission holder.");
            pair.Entered.SetResult();
            return new(pair.Release.Task);
        }

        var attempt = Interlocked.Increment(ref pair.FollowerEntries);
        if (key != pair.Key || !pair.Release.Task.IsCompletedSuccessfully || attempt > pair.Expected)
            throw new InvalidOperationException("Unexpected, retargeted or premature admission follower.");
        if (pair.Expected == 2 && attempt == 1)
        {
            Interlocked.Increment(ref pair.Unavailable);
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Transient admission feature response.");
        }
        return new(key);
    }
}

internal static class RpcAdmissionRetryFeatureRunner
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_short = TimeSpan.FromSeconds(1);
    private enum Outcome { First, Recovered, Deadline, Canceled }

    internal static Task RunAsync(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Build Release before running the feature matrix.");
#else
        if (args is not [("allocation" or "performance"), var profile, var path] ||
            Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new ArgumentException("Expected admission/retry mode, profile and output on .NET 10 JIT.");
        var outcome = profile switch
        {
            "tcp-unary-admission-retry-deadline-first" => Outcome.First,
            "tcp-unary-admission-retry-deadline-recovered" => Outcome.Recovered,
            _ => throw new ArgumentException("Invalid admission/retry profile.")
        };
        return ExecuteAsync(args[0], profile, path, outcome).WaitAsync(TimeSpan.FromSeconds(60));
#endif
    }

    private static async Task ExecuteAsync(string mode, string profile, string path, Outcome scenario)
    {
        var allocation = mode == "allocation";
        var service = new FeatureAdmissionRetryService();
        var sb = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .ReplaceService<IFeatureAdmissionRetry>(service)
            .UseAdmissionControl(options =>
            {
                options.Global.UseConcurrency(1);
                options.MaxQueuedCalls = 1;
                options.MaxQueuedBytes = 64 * 1024;
                options.MaxQueueDelay = TimeSpan.FromSeconds(30);
            });
        var port = ((IPEndPoint)sb.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)sb.Build();
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseRequestTimeout(FeatureAdmissionRetryService.Budget)
            .UseRetry(options =>
            {
                options.MaxAttempts = 2;
                options.InitialBackoff = TimeSpan.Zero;
                options.MaxBackoff = TimeSpan.Zero;
                options.JitterRatio = 0;
            }).Build();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.StartAsync(startup.Token).ConfigureAwait(false);
        await client.ConnectAsync(startup.Token).ConfigureAwait(false);
        var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IFeatureAdmissionRetry>(client, startup.Token)
            .ConfigureAwait(false);
        startup.Dispose();
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var connection) || selector.ObservedSession is not { } observed)
            throw new InvalidOperationException("Missing prepared admission/retry Session.");
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry ?? throw new InvalidOperationException("No server registry.");
        var peer = registry.SnapshotActive().Single();
        if (observed.PhysicalSessionId == Guid.Empty || observed.PhysicalSessionId != peer.VersionSessionIdentity ||
            !connection.Session.IsPlainTcp || !peer.Session.IsPlainTcp)
            throw new InvalidOperationException("Endpoints did not agree on the original TCP Session.");
        var kernel = server.AdmissionStateKernelForTests ?? throw new InvalidOperationException("No admission kernel.");
        var limiter = server.CurrentAdmissionProgramForTests?.Controller.GlobalConcurrencyStateForTests
            ?? throw new InvalidOperationException("No native concurrency limiter.");

        using var caller = new CancellationTokenSource();
        var key = 0;
        // Each control must queue, retire while its holder is still active and drain on this Session.
        // The successful two-attempt control also proves Retry is active on the first-success profile.
        var timeout = await ExerciseAsync(Outcome.Deadline, caller.Token, null).ConfigureAwait(false);
        Drain();
        using var cancel = new CancellationTokenSource();
        var cancellation = await ExerciseAsync(Outcome.Canceled, cancel.Token, cancel).ConfigureAwait(false);
        Drain();
        var recovery = await ExerciseAsync(Outcome.Recovered, caller.Token, null).ConfigureAwait(false);
        Drain();
        for (var i = 0; i < 12; i++)
            _ = await ExerciseAsync(scenario, caller.Token, null).ConfigureAwait(false);
        Drain();

        using var process = Process.GetCurrentProcess();
        var rows = new List<Sample>();
        if (allocation)
        {
            for (var round = 0; round < 2; round++)
            {
                foreach (var n in new[] { 16, 64 })
                {
                    await MeasureAsync("harness", n).ConfigureAwait(false);
                    await MeasureAsync("rpc", n).ConfigureAwait(false);
                }
            }
        }
        else
            await MeasureAsync("rpc", 128).ConfigureAwait(false);

        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, new
        {
            schemaVersion = 1,
            featureProfile = profile,
            mode,
            shape = "prepared-unary-int32-admission-retry-deadline",
            transport = "tcp-loopback-same-process",
            runtimeProfile = "Balanced",
            configuration = "Release",
            runtimePatch = Environment.Version.ToString(),
            jit = true,
            concurrency = 2,
            physicalSession = observed.PhysicalSessionId,
            accounting = "client-server-process-total",
            latencyKind = "queued-follower",
            frequency = Stopwatch.Frequency,
            activation = new
            {
                timeout,
                cancellation,
                recovery,
                sameSessionDrained = true,
                budgetTicks = FeatureAdmissionRetryService.Budget.Ticks,
                shortBudgetTicks = s_short.Ticks
            },
            samples = rows
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true })
            .ConfigureAwait(false);

        async Task<PairProof> ExerciseAsync(Outcome outcome, CancellationToken token,
            CancellationTokenSource? cancelSource, bool timed = false)
        {
            var expected = outcome switch { Outcome.First => 1, Outcome.Recovered => 2, _ => 0 };
            var id = ++key;
            // A previous caller may have resumed before its pending slot and admission charges retired.
            var check = Stopwatch.GetTimestamp();
            while (connection.PendingCalls.ActiveCount != 0 || kernel.ActivePermits != 0 ||
                   kernel.QueuedCalls != 0 || kernel.QueuedBytes != 0 || limiter.WaitingCount != 0)
            {
                if (Stopwatch.GetElapsedTime(check) >= s_guard)
                    throw new TimeoutException("Previous admission/retry pair retained pending or admission state.");
                await Task.Yield();
            }
            var before = service.Entries;
            var pair = service.Arm(id, expected);
            Task<int>? holder = null, follower = null;
            var changed = false;
            try
            {
                holder = rpc.RunAsync(-id, CancellationToken.None).AsTask();
                await pair.Entered.Task.WaitAsync(s_guard).ConfigureAwait(false);
                if (outcome == Outcome.Deadline)
                {
                    // This invocation alone captures a shorter product deadline. The active
                    // holder already owns its 15 s budget. The queue limit is deliberately longer.
                    PublishTimeout(s_short);
                    changed = true;
                }
                var start = timed ? Stopwatch.GetTimestamp() : 0;
                follower = rpc.RunAsync(id, token).AsTask();
                var queueStart = Stopwatch.GetTimestamp();
                while ((kernel.QueuedCalls != 1 || kernel.QueuedBytes <= 0 || limiter.WaitingCount != 1) &&
                       !holder.IsCompleted && !follower.IsCompleted)
                {
                    if (Stopwatch.GetElapsedTime(queueStart) >= s_guard)
                        throw new TimeoutException("Follower did not enter the native queue.");
                    await Task.Yield();
                }
                var charge = kernel.QueuedBytes;
                var waiters = limiter.WaitingCount;
                var pending = connection.PendingCalls.ActiveCount;
                if (!SameSession() || holder.IsCompleted || follower.IsCompleted || pair.FollowerEntries != 0 ||
                    kernel.ActivePermits != 1 || kernel.QueuedCalls != 1 || charge <= 0 || waiters != 1 || pending != 2)
                    throw new InvalidOperationException("Missing live queued follower behind one admitted holder.");

                string terminal;
                int? heldAfterTerminal = null;
                if (expected == 0)
                {
                    cancelSource?.Cancel();
                    // WaitAsync is only a watchdog. A TimeoutException is never accepted here.
                    try
                    {
                        await follower.WaitAsync(s_guard).ConfigureAwait(false);
                        throw new InvalidOperationException("Expected a canceled or expired queued call.");
                    }
                    catch (SharpLinkException e) when (outcome == Outcome.Deadline &&
                        e.Code == SharpLinkErrorCode.DeadlineExceeded && !token.IsCancellationRequested)
                    {
                        terminal = "DeadlineExceeded";
                    }
                    catch (OperationCanceledException e) when (outcome == Outcome.Canceled &&
                        token.IsCancellationRequested && e.CancellationToken == token)
                    {
                        terminal = "CallerCanceled";
                    }
                    var wait = Stopwatch.GetTimestamp();
                    while (limiter.WaitingCount != 0 || kernel.QueuedCalls != 0 || kernel.QueuedBytes != 0 ||
                           connection.PendingCalls.ActiveCount != 1)
                    {
                        if (holder.IsCompleted || Stopwatch.GetElapsedTime(wait) >= s_guard)
                            throw new TimeoutException("Terminal follower did not retire while the holder stayed active.");
                        await Task.Yield();
                    }
                    heldAfterTerminal = kernel.ActivePermits;
                    if (!SameSession() || holder.IsCompleted || heldAfterTerminal != 1 || pair.FollowerEntries != 0)
                        throw new InvalidOperationException("Terminal follower disturbed the original held request.");
                    pair.Release.SetResult(-id);
                }
                else
                {
                    pair.Release.SetResult(-id);
                    if (await follower.ConfigureAwait(false) != id)
                        throw new InvalidOperationException("Wrong queued or retried result.");
                    terminal = "Succeeded";
                }
                var ticks = timed ? Stopwatch.GetTimestamp() - start : 0;
                if (await holder.ConfigureAwait(false) != -id || pair.HolderEntries != 1 ||
                    pair.FollowerEntries != expected || pair.Unavailable != (expected == 2 ? 1 : 0) ||
                    pair.PositiveDeadlines != 1 + expected || service.Entries - before != 1 + expected)
                    throw new InvalidOperationException("Admission/retry handler entries, keys or deadline coverage disagreed.");
                return new(terminal, charge, waiters, pending, heldAfterTerminal, pair.HolderEntries,
                    pair.FollowerEntries, pair.Unavailable, pair.PositiveDeadlines, ticks);
            }
            catch
            {
                pair.Release.TrySetResult(-id);
                await ObserveAsync(follower).ConfigureAwait(false);
                await ObserveAsync(holder).ConfigureAwait(false);
                throw;
            }
            finally
            {
                service.Disarm(pair);
                if (changed)
                    PublishTimeout(FeatureAdmissionRetryService.Budget);
            }
        }

        void PublishTimeout(TimeSpan timeout)
        {
            var control = (ISharpLinkClientRequestTimeoutControl)client;
            if (!client.UpdateRequestTimeout(timeout).Succeeded || control.GetRequestTimeoutPolicySnapshot().Timeout != timeout)
                throw new InvalidOperationException("Product timeout policy did not change.");
        }

        async Task MeasureAsync(string kind, int count)
        {
            Drain();
            var before = service.Entries;
            var nativeWaits = 0;
            var holders = 0;
            var followers = 0;
            var unavailable = 0;
            var positives = 0;
            var latencies = allocation ? null : new long[count];
            var bytes = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
            var cpu = allocation ? 0 : process.TotalProcessorTime.Ticks;
            var stamp = allocation ? 0 : Stopwatch.GetTimestamp();
            for (var i = 0; i < count; i++)
            {
                if (kind == "harness")
                {
                    GC.KeepAlive(rpc);
                    continue;
                }
                var result = await ExerciseAsync(scenario, caller.Token, null, timed: !allocation).ConfigureAwait(false);
                nativeWaits += result.NativeWaiters;
                holders += result.HolderEntries;
                followers += result.FollowerEntries;
                unavailable += result.Unavailable;
                positives += result.PositiveDeadlines;
                if (latencies is not null)
                    latencies[i] = result.LatencyTicks;
            }
            var logical = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
            var elapsed = allocation ? 0 : Stopwatch.GetTimestamp() - stamp;
            var cpuTicks = allocation ? 0 : process.TotalProcessorTime.Ticks - cpu;
            Drain();
            var physical = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
            var completed = kind == "rpc" ? count : 0;
            // Includes the holder and each follower handler entry, not transport sends or retry decisions.
            var handlerEntries = service.Entries - before;
            if (nativeWaits != completed || holders != completed || followers != completed + unavailable ||
                unavailable != (scenario == Outcome.Recovered ? completed : 0) ||
                handlerEntries != holders + followers || positives != handlerEntries)
                throw new InvalidOperationException("Expected exactly one queued follower per pair and no extra handler entries.");
            rows.Add(new(kind, count, completed, 2 * completed, nativeWaits, holders, followers, handlerEntries, unavailable,
                positives, true, bytes, logical, physical, elapsed, cpuTicks, latencies));
        }

        bool SameSession() => client.ReadyConnectionCount == 1 && connection.CanAcceptCalls &&
            selector.TryGetConnection(out var c) && ReferenceEquals(c, connection) &&
            registry.TryGetValue(peer.Session.Id, out var s) && ReferenceEquals(s, peer) && peer.Session.CanAcceptCalls;

        void Drain()
        {
            var start = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (SameSession())
            {
                if (((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
                    connection.ActiveCallCount == 0 && connection.CallAdmissionReservationCount == 0 &&
                    connection.PendingCalls.ActiveCount == 0 && connection.PendingCalls.ActiveInputProducerCount == 0 &&
                    connection.Session.QueuedSendBytes == 0 && connection.Session.HasPendingSendPumpIdleWait &&
                    server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
                    peer.ActiveCalls == 0 && peer.CallCancellations.Count == 0 && peer.PreparedBindings.Snapshot().Users == 0 &&
                    peer.Session.QueuedSendBytes == 0 && peer.Session.HasPendingSendPumpIdleWait &&
                    kernel.ActivePermits == 0 && kernel.QueuedCalls == 0 && kernel.QueuedBytes == 0 && limiter.WaitingCount == 0)
                    return;
                if (Stopwatch.GetElapsedTime(start) >= s_guard)
                    throw new TimeoutException("Admission/retry did not physically drain.");
                spin.SpinOnce();
            }
            throw new InvalidOperationException("Admission/retry Session changed.");
        }
    }

    private static async Task ObserveAsync(Task<int>? task)
    {
        if (task is null) return;
        try { await task.WaitAsync(s_guard).ConfigureAwait(false); }
        catch (Exception) { /* Preserve the original failure after bounded cleanup. */ }
    }

    private readonly record struct PairProof(string Terminal, long QueuedBytes, int NativeWaiters, int PendingWhileHeld,
        int? PermitsAfterFollowerTerminal, int HolderEntries, int FollowerEntries, int Unavailable,
        int PositiveDeadlines, long LatencyTicks);
    private sealed record Sample(string Kind, int RequestedIterations, int CompletedIterations, int LogicalCompleted,
        int NativeWaits, int HolderEntries, int FollowerEntries, int HandlerEntries, int Unavailable, int PositiveDeadlines,
        bool SameSessionDrained, long StartAllocatedBytes, long LogicalAllocatedBytes, long DrainedAllocatedBytes,
        long ElapsedTicks, long CpuTicks, long[]? LatencyTicks);
}
