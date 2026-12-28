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
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

// End-to-end cost of one Call scope, including the business handler, both asynchronous
// disposals and their witnesses. Not a measurement of framework overhead in isolation.
internal static class RpcCallLifetimeFeatureRunner
{
    private const string Profile = "tcp-unary-call-di-async-dispose";
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    internal static async Task RunAsync(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        await Task.CompletedTask;
        throw new InvalidOperationException("Build Release before running the Call DI profile.");
#else
        if (args is not [("performance" or "witness" or "allocation"), Profile, var path] ||
            Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new ArgumentException("Expected Call DI mode, profile and report on .NET 10 JIT.");

        var report = await ExerciseAsync(args[0]).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, report);
#endif
    }

    private static async Task<object> ExerciseAsync(string mode)
    {
        var timed = mode == "performance";
        var warmupOperations = timed ? 64 : 2;
        var operations = timed ? 512 : 4;
        var state = new Lifetime();
        await using var provider = new ServiceCollection()
            .AddScoped(_ => new Dependency(state))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var sb = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseServiceProvider(provider)
            .DisableAutomaticServiceRegistration()
            .ReplaceService<IRpcAllocationBaseline>(
                static scope => new CallService(scope.GetRequiredService<Dependency>()), SharpLinkServiceLifetime.Call);
        var port = ((IPEndPoint)sb.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)sb.Build();
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .DisableRequestTimeout().Build();

        IRpcAllocationBaseline rpc;
        using (var startup = new CancellationTokenSource(Watchdog))
        {
            await server.StartAsync(startup.Token).ConfigureAwait(false);
            await client.ConnectAsync(startup.Token).ConfigureAwait(false);
            rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcAllocationBaseline>(client, startup.Token)
                .ConfigureAwait(false);
        }
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var original) || selector.ObservedSession is not { } peer)
            throw new InvalidOperationException("Missing prepared client Session.");
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry ?? throw new InvalidOperationException("No server registry.");
        var remote = registry.SnapshotActive().Single();
        if (peer.PhysicalSessionId == Guid.Empty || peer.PhysicalSessionId != remote.VersionSessionIdentity ||
            !original.Session.IsPlainTcp || !remote.Session.IsPlainTcp)
            throw new InvalidOperationException("Expected one matching physical TCP Session.");
        state.Check(0);

        // Only the first call has externally held gates. Real registrations come first;
        // neither receipt can finish while held, even if a logical result is published.
        var canary = rpc.AddAsync(0, 1).AsTask();
        try
        {
            await state.ServiceGate.Entered.Task.WaitAsync(Watchdog).ConfigureAwait(false);
            if (state.Handler.GetCounts() != new HandlerCounts(1, 1, 1, 1) || state.Services.Registered != 1 ||
                state.Services.Consumed != 0 || state.Scopes.Registered != 0 || state.Scopes.Consumed != 0)
                throw new InvalidOperationException("The service did not hold the scope after the handler.");
            state.ServiceGate.Release.TrySetResult();
            await state.ScopeGate.Entered.Task.WaitAsync(Watchdog).ConfigureAwait(false);
            if (state.Services.Consumed != 1 || state.Scopes.Registered != 1 || state.Scopes.Consumed != 0)
                throw new InvalidOperationException("The dependency was not held after service disposal.");
        }
        finally
        {
            state.ServiceGate.Release.TrySetResult();
            state.ScopeGate.Release.TrySetResult();
        }
        if (await canary.WaitAsync(Watchdog).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Wrong Call DI canary result.");
        Drain(1);
        if (mode == "allocation")
            return await MeasureAllocationAsync(server, remote, rpc, state, peer.PhysicalSessionId, Drain)
                .ConfigureAwait(false);
        for (var i = 2; i <= warmupOperations + 1; i++)
            Verify(await rpc.AddAsync(0, i).ConfigureAwait(false), i);
        var before = warmupOperations + 1;
        Drain(before);

        using var process = timed ? Process.GetCurrentProcess() : null;
        var latencyTicks = timed ? new long[operations] : null;
        var cpu = process?.TotalProcessorTime.Ticks;
        var start = timed ? Stopwatch.GetTimestamp() : 0L;
        var completed = 0;
        for (var i = 0; i < operations; i++)
        {
            var sequence = before + i + 1;
            var tick = timed ? Stopwatch.GetTimestamp() : 0L;
            var result = await rpc.AddAsync(0, sequence).ConfigureAwait(false);
            if (latencyTicks is not null)
                latencyTicks[i] = Stopwatch.GetTimestamp() - tick;
            Verify(result, sequence);
            completed++;
        }
        long? elapsedTicks = timed ? Stopwatch.GetTimestamp() - start : null;
        var cpuTicks = process?.TotalProcessorTime.Ticks - cpu;
        Drain(before + operations);
        var lifecycleWitness = Capture(state, before, completed);

        // Reuse is a real RPC after the measured window, not a connected flag.
        var recovery = before + operations + 1;
        Verify(await rpc.AddAsync(0, recovery).ConfigureAwait(false), recovery);
        Drain(recovery);
        return new
        {
            schemaVersion = 1,
            featureProfile = Profile,
            mode,
            configuration = "Release",
            runtimePatch = Environment.Version.ToString(),
            jit = true,
            runtimeProfile = "Balanced",
            shape = "prepared-generated-unary-int32-int32-to-int32",
            transport = "tcp-loopback-same-process",
            concurrency = 1,
            accounting = "client-server-process-total",
            physicalSession = peer.PhysicalSessionId,
            operations,
            warmupOperations,
            frequency = timed ? (long?)Stopwatch.Frequency : null,
            elapsedTicks,
            cpuTicks,
            latencyTicks,
            sameSessionDrained = true,
            sameSessionReused = true,
            activation = new { serviceHeld = true, scopeHeld = true },
            lifecycleWitness
        };

        void Drain(int expected)
        {
            var since = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (client.ReadyConnectionCount == 1 && original.CanAcceptCalls &&
                   selector.TryGetConnection(out var c) && ReferenceEquals(c, original) &&
                   registry.TryGetValue(remote.Session.Id, out var s) && ReferenceEquals(s, remote) &&
                   remote.Session.CanAcceptCalls)
            {
                var drain = new RpcAllocationBaselineFixture.DrainState(
                    true, ((ISharpLinkClientDrainInspector)client).ActiveCallCount, original.ActiveCallCount,
                    original.CallAdmissionReservationCount, original.Session.QueuedSendBytes,
                    original.Session.HasPendingSendPumpIdleWait, server.ActiveCallCountForDiagnostics,
                    server.PendingCallAdmissionsForDiagnostics, remote.ActiveCalls, remote.CallCancellations.Count,
                    remote.Session.QueuedSendBytes, remote.Session.HasPendingSendPumpIdleWait);
                if (drain.IsDrained && remote.PreparedBindings.Snapshot().Users == 0 &&
                    Volatile.Read(ref state.Scopes.Consumed) == expected)
                {
                    state.Check(expected);
                    return;
                }
                if (Stopwatch.GetElapsedTime(since) >= Watchdog)
                    throw new TimeoutException($"Call DI did not drain: {drain}; scopes {state.Scopes.Consumed}/{expected}.");
                spin.SpinOnce();
            }
            throw new InvalidOperationException("The original Call DI Session changed.");
        }
    }

    private static object Capture(Lifetime state, int before, int completed)
    {
        var handler = state.Handler.GetCounts().Since(new HandlerCounts(before, before, before, before));
        return new
        {
            handlerEntered = handler.Calls,
            handlerPending = handler.Registered,
            handlerPublished = handler.Published,
            handlerConsumed = handler.Consumed,
            serviceCreated = state.Services.Created - before,
            serviceDisposePending = state.Services.Registered - before,
            serviceDisposed = state.Services.Consumed - before,
            scopeCreated = state.Scopes.Created - before,
            scopeDisposePending = state.Scopes.Registered - before,
            scopeDisposed = state.Scopes.Consumed - before,
            completed,
            distinctOwners = state.DistinctOwners - before
        };
    }

    private static async Task<object> MeasureAllocationAsync(SharpLinkServer server, ServerConnectionState remote,
        IRpcAllocationBaseline rpc, Lifetime state, Guid physicalSession, Action<int> drain)
    {
        // Resolve the real, static Call registration once. The local arm skips transport
        // and dispatch, not Call activation, the handler, or either DisposeAsync path.
        // This private owner always awaits the disposal receipt once. The TCP arm
        // retains its own normal fast/fallback choice, including completion races.
        var registry = typeof(SharpLinkServer).GetField("_serviceModuleRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerServiceModuleRegistry ?? throw new InvalidOperationException("No service registry.");
        var registration = registry.ServicesStorage.Values.Single(r => r.ContractType == typeof(IRpcAllocationBaseline));
        if (registration.Lifetime != SharpLinkServiceLifetime.Call)
            throw new InvalidOperationException("Expected the original Call registration.");

        const int warmupPerArm = 64;
        var sequence = 1; // The held real RPC has consumed both disposal receipts.
        for (var i = 0; i < warmupPerArm; i++)
        {
            Verify(await rpc.AddAsync(0, ++sequence).ConfigureAwait(false), sequence);
            drain(sequence);
            var lease = await registration.AcquireAsync(remote, isStream: false).ConfigureAwait(false);
            try
            {
                Verify(await ((IRpcAllocationBaseline)lease.Service).AddAsync(0, ++sequence).ConfigureAwait(false), sequence);
            }
            finally { await lease.DisposeForAwaitingCallAsync().ConfigureAwait(false); }
        }
        drain(sequence);

        (string Kind, int Count)[] windows =
        [
            ("empty", 0), ("host", 64), ("tcp", 64), ("host", 256), ("tcp", 256),
            ("empty", 0), ("tcp", 256), ("host", 256), ("tcp", 64), ("host", 64)
        ];
        var samples = new object[windows.Length];
        for (var row = 0; row < windows.Length; row++)
        {
            var (kind, count) = windows[row];
            var before = sequence;
            var local = kind == "host";
            drain(before);
            var start = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < count; i++)
            {
                sequence++;
                if (local)
                {
                    var lease = await registration.AcquireAsync(remote, isStream: false).ConfigureAwait(false);
                    try
                    {
                        var service = (IRpcAllocationBaseline)lease.Service;
                        Verify(await service.AddAsync(0, sequence).ConfigureAwait(false), sequence);
                    }
                    finally { await lease.DisposeForAwaitingCallAsync().ConfigureAwait(false); }
                }
                else
                    Verify(await rpc.AddAsync(0, sequence).ConfigureAwait(false), sequence);
            }
            var logical = GC.GetTotalAllocatedBytes(precise: true);
            drain(sequence);
            var drained = GC.GetTotalAllocatedBytes(precise: true);
            samples[row] = new
            {
                kind,
                count,
                start,
                logical,
                drained,
                sameSessionDrained = true,
                lifecycleWitness = Capture(state, before, sequence - before)
            };
        }
        Verify(await rpc.AddAsync(0, ++sequence).ConfigureAwait(false), sequence);
        drain(sequence);
        return new
        {
            schemaVersion = 1,
            featureProfile = Profile,
            mode = "allocation",
            configuration = "Release",
            runtimePatch = Environment.Version.ToString(),
            jit = true,
            runtimeProfile = "Balanced",
            shape = "prepared-generated-unary-int32-int32-to-int32",
            transport = "tcp-loopback-same-process",
            concurrency = 1,
            accounting = "client-server-process-total",
            physicalSession,
            warmupPerArm,
            hostBoundary = "registered-call-awaiting-lease-without-transport-or-dispatch",
            activation = new { serviceHeld = true, scopeHeld = true },
            sameSessionDrained = true,
            sameSessionReused = true,
            samples
        };
    }

    private static void Verify(int actual, int expected)
    {
        if (actual != expected)
            throw new InvalidOperationException($"Expected result {expected}, got {actual}.");
    }

    private sealed class Gate
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Counts
    {
        internal int Created;
        internal int Registered;
        internal int Consumed;
        internal bool Matches(int n) => Created == n && Registered == n && Consumed == n;
    }

    private sealed class Lifetime
    {
        internal readonly RpcAllocationBaselineService Handler = new(1, suspend: true);
        internal readonly Counts Services = new();
        internal readonly Counts Scopes = new();
        internal readonly Gate ServiceGate = new();
        internal readonly Gate ScopeGate = new();
        internal int DistinctOwners;

        internal void Check(int count)
        {
            if (Handler.GetCounts() != new HandlerCounts(count, count, count, count) ||
                !Services.Matches(count) || !Scopes.Matches(count) || DistinctOwners != count)
                throw new InvalidOperationException($"Missing or duplicate Call DI lifecycle events at call {count}.");
        }
    }

    // One-shot source on each actual owner. No reset, pooling or artificial delay.
    // Only queue completion after the consumer has registered its continuation.
    private abstract class AsyncOwner(Counts counts, Gate gate) : IAsyncDisposable, IValueTaskSource, IThreadPoolWorkItem
    {
        private ManualResetValueTaskSourceCore<bool> _receipt = new() { RunContinuationsAsynchronously = true };
        private int _started;
        private int _consumed;
        internal readonly int Id = Interlocked.Increment(ref counts.Created);

        protected abstract void CheckPriorStage();
        protected virtual void Consumed() { }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
                throw new InvalidOperationException("Call DI owner disposed twice.");
            CheckPriorStage();
            return new ValueTask(this, _receipt.Version);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _receipt.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _receipt.OnCompleted(continuation, state, token, flags);
            Interlocked.Increment(ref counts.Registered);
            if (Id == 1)
            {
                gate.Release.Task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(Execute);
                gate.Entered.TrySetResult();
            }
            else
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        public void Execute() => _receipt.SetResult(true);

        public void GetResult(short token)
        {
            _receipt.GetResult(token);
            if (Interlocked.Exchange(ref _consumed, 1) != 0)
                throw new InvalidOperationException("Call DI disposal consumed twice.");
            Interlocked.Increment(ref counts.Consumed);
            Consumed();
        }
    }

    private sealed class Dependency(Lifetime state) : AsyncOwner(state.Scopes, state.ScopeGate)
    {
        internal Lifetime State { get; } = state;
        internal int ServiceReturned;

        protected override void CheckPriorStage()
        {
            if (Volatile.Read(ref ServiceReturned) != 1)
                throw new InvalidOperationException("Scope disposal preceded service disposal consumption.");
        }
    }

    private sealed class CallService(Dependency dependency)
        : AsyncOwner(dependency.State.Services, dependency.State.ServiceGate), IRpcAllocationBaseline
    {
        private int _entered;

        public ValueTask<int> AddAsync(int left, int right)
        {
            if (left != 0 || Id != right || dependency.Id != right || Interlocked.Exchange(ref _entered, 1) != 0)
                throw new InvalidOperationException("A Call service or scoped dependency was reused.");
            Interlocked.Increment(ref dependency.State.DistinctOwners);
            return dependency.State.Handler.AddAsync(left, right);
        }

        protected override void CheckPriorStage()
        {
            if (Volatile.Read(ref _entered) != 1 || dependency.State.Handler.GetCounts().Consumed != Id)
                throw new InvalidOperationException("Service disposal preceded handler consumption.");
        }

        protected override void Consumed() => Volatile.Write(ref dependency.ServiceReturned, 1);
    }
}
