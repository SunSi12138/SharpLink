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
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IRpcUnaryFeatureProbe : IService
{
    [NonCancellable]
    ValueTask<int> TypedAsync(int value);

    [Idempotent, NonCancellable]
    ValueTask<int> RetryAsync(int value);
}

[RpcService]
public sealed class RpcUnaryFeatureProbe : IRpcUnaryFeatureProbe
{
    internal const int Canary = -1000;
    internal const int DeadlineCanary = -1001;
    internal volatile TaskCompletionSource<int>? DeadlineGate;
    internal volatile bool HeldHandlerEntered;
    private readonly bool _failFirst;
    private readonly bool _exhaust;
    private readonly int _attemptsPerKey;
    private int _positiveEntries;
    private int _lastRetryKey = int.MinValue;
    private int _attempts;
    private int _unavailable;

    // The generator also needs a default factory; the smoke registers an explicit instance.
    public RpcUnaryFeatureProbe() { }

    internal RpcUnaryFeatureProbe(bool failFirst, bool exhaust, int attemptsPerKey)
        => (_failFirst, _exhaust, _attemptsPerKey) = (failFirst, exhaust, attemptsPerKey);

    // c1, increasing positive keys only. A repeated or missing physical entry must
    // not be offset by a different request with too few or too many attempts.
    internal int VerifiedKeys => _attemptsPerKey == 0 ? 0 : Volatile.Read(ref _positiveEntries) / _attemptsPerKey;

    internal int Attempts => Volatile.Read(ref _attempts);
    internal int Unavailable => Volatile.Read(ref _unavailable);

    public ValueTask<int> TypedAsync(int value)
    {
        Interlocked.Increment(ref _attempts);
        return new(value);
    }

    public ValueTask<int> RetryAsync(int value)
    {
        Interlocked.Increment(ref _attempts);
        if (value == DeadlineCanary && DeadlineGate is { } gate)
        {
            HeldHandlerEntered = true;
            return new(gate.Task);
        }
        if (value > 0 && _attemptsPerKey != 0 &&
            (Interlocked.Increment(ref _positiveEntries) - 1) / _attemptsPerKey + 1 != value)
            throw new InvalidOperationException("Unexpected physical attempt key or retry order.");
        // Always let the negative activation key recover. Only positive business
        // keys exhaust the real two-attempt policy on the failure profile.
        if ((_exhaust && value > 0) || ((_failFirst || value == Canary) &&
            Interlocked.Exchange(ref _lastRetryKey, value) != value))
        {
            Interlocked.Increment(ref _unavailable);
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Feature smoke transient response.");
        }
        return new(value);
    }
}

internal static class RpcUnaryFeatureRunner
{
    private const int ServerOffset = 17;
    private const int ClientMultiplier = 3;
    private const int TimedCalls = 1024;
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(45);

    internal static Task RunAsync(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Build Release before running the feature matrix.");
#else
        if (args is not [("allocation" or "performance"), var profile, var path] ||
            Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new ArgumentException("Expected Unary feature mode, profile, and report on .NET 10 JIT.");
        return RunProfileAsync(args[0], profile, path).WaitAsync(s_timeout);
#endif
    }

    private static async Task RunProfileAsync(string mode, string profile, string path)
    {
        var scenario = profile switch
        {
            "tcp-unary-idempotent-off" => Scenario.Off,
            "tcp-unary-idempotent-deadline" => Scenario.Deadline,
            "tcp-unary-idempotent-retry-deadline-typed-meter" => Scenario.Combined,
            "tcp-unary-idempotent-retry-deadline-typed-meter-recovered" => Scenario.Recovered,
            RpcRetryActivityWitness.Prefix + "none" or RpcRetryActivityWitness.Prefix + "propagation" or
                RpcRetryActivityWitness.Prefix + "all-data" => Scenario.Recovered,
            "tcp-unary-idempotent-retry-deadline-typed-meter-exhausted" => Scenario.Exhausted,
            "tcp-unary-typed" => Scenario.Typed,
            "tcp-unary-typed-deadline" => Scenario.TypedDeadline,
            "tcp-unary-retry-first" => Scenario.RetryFirst,
            "tcp-unary-retry-once" => Scenario.RetryOnce,
            _ => throw new ArgumentException("Invalid Unary feature profile.")
        };
        var exhausted = scenario == Scenario.Exhausted;
        var secondAttempt = scenario is Scenario.Recovered or Scenario.Exhausted;
        var combined = secondAttempt || scenario == Scenario.Combined;
        var matched = combined || scenario is Scenario.Off or Scenario.Deadline;
        var retry = combined || scenario is Scenario.RetryFirst or Scenario.RetryOnce;
        var typed = combined || scenario is Scenario.Typed or Scenario.TypedDeadline;
        var deadline = combined || scenario is Scenario.TypedDeadline or Scenario.Deadline;
        var meterEnabled = combined;
        var attemptsPerKey = secondAttempt ? 2 : combined ? 1 : 0;
        var allocation = mode == "allocation";
        // Performance records latency per successful logical call. Exhaustion has
        // no successful calls and the failure path does not populate latency ticks.
        if (exhausted && !allocation)
            throw new ArgumentException("The exhausted idempotent profile is allocation-only.");
        var service = new RpcUnaryFeatureProbe(scenario is Scenario.RetryOnce or Scenario.Recovered,
            exhausted, attemptsPerKey);
        var serverHook = !typed ? null : new TypedResponse(serverSide: true, countHits: combined);
        var clientHook = !typed ? null : new TypedResponse(serverSide: false, countHits: combined);
        var sb = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        sb.ReplaceService<IRpcUnaryFeatureProbe>(service);
        var port = ((IPEndPoint)sb.Transport!.LocalEndPoint!).Port;

        var cb = SharpLinkClientBuilder.Create().UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        if (deadline)
            cb.UseRequestTimeout(TimeSpan.FromSeconds(5));
        else
            cb.DisableRequestTimeout();
        if (serverHook is not null && clientHook is not null)
        {
            sb.AddTypedInterceptorRegistration(SharpLinkInterceptorRegistration.Response<int>(serverHook));
            cb.AddTypedInterceptorRegistration(SharpLinkInterceptorRegistration.Response<int>(clientHook));
        }
        if (retry)
        {
            cb.UseRetry(options =>
            {
                options.MaxAttempts = 2;
                options.InitialBackoff = TimeSpan.Zero;
                options.MaxBackoff = TimeSpan.Zero;
                options.JitterRatio = 0;
            });
        }

        await using var server = (SharpLinkServer)sb.Build();
        await using var client = (SharpLinkClient)cb.Build();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.StartAsync(startup.Token).ConfigureAwait(false);
        await client.ConnectAsync(startup.Token).ConfigureAwait(false);
        var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcUnaryFeatureProbe>(client, startup.Token).ConfigureAwait(false);
        startup.Dispose();
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var clientConnection) || selector.ObservedSession is not { } observed)
            throw new InvalidOperationException("No prepared original Unary feature Session.");
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry ?? throw new InvalidOperationException("No server connection registry.");
        var serverConnection = registry.SnapshotActive().Single();
        if (observed.PhysicalSessionId == Guid.Empty || observed.PhysicalSessionId != serverConnection.VersionSessionIdentity)
            throw new InvalidOperationException("Unary feature endpoints disagree on the original Session.");

        // Each activation probe is outside both windows. Retry-first must still prove that
        // Retry is enabled even though its measured calls all succeed on their first attempt.
        // The reserved retry key fails its first attempt even when failFirst is false.
        var canary = matched && !retry ? -1002 : RpcUnaryFeatureProbe.Canary;
        CheckResult(canary, await InvokeAsync(canary).ConfigureAwait(false));
        WaitUntilDrained();
        var attempts = service.Attempts;
        var unavailable = service.Unavailable;
        if (scenario == Scenario.Deadline)
            await VerifyDeadlineAsync().ConfigureAwait(false);
        var activation = new Activation(attempts, unavailable,
            clientHook?.CanaryHits ?? 0, serverHook?.CanaryHits ?? 0,
            clientHook?.CanaryDeadlineTicks, serverHook?.CanaryDeadlineTicks, true,
            scenario == Scenario.Deadline ? SharpLinkErrorCode.DeadlineExceeded.ToString() : null);
        if (activation.Attempts != (retry ? 2 : 1) || activation.Unavailable != (retry ? 1 : 0) ||
            activation.ClientTypedHits != (typed ? 1 : 0) || activation.ServerTypedHits != (typed ? 1 : 0) ||
            !DeadlineMatches(activation.ClientCanaryDeadlineTicks) || !DeadlineMatches(activation.ServerCanaryDeadlineTicks))
            throw new InvalidOperationException("Unary feature activation proof did not match the selected profile: " + activation);

        // Do not attribute canary failures or the forced timeout to successful calls.
        using var meter = matched ? new RpcAllocationMeterWitness(meterEnabled,
            typeof(IRpcUnaryFeatureProbe), nameof(IRpcUnaryFeatureProbe.RetryAsync), retryOutcomes: secondAttempt) : null;
        using var activity = RpcRetryActivityWitness.Create(profile);
        var nextKey = 0;
        for (var i = 0; i < 512; i++)
        {
            var key = ++nextKey;
            try
            {
                CheckResult(key, await InvokeAsync(key).ConfigureAwait(false));
                if (exhausted)
                    throw new InvalidOperationException("Retry exhaustion succeeded during warmup.");
            }
            catch (SharpLinkException ex) when (exhausted && ex.Code == SharpLinkErrorCode.Unavailable) { }
        }
        WaitUntilDrained();

        activity?.VerifyWindow(default, 512);
        using var process = Process.GetCurrentProcess();
        var samples = new List<Sample>();
        if (allocation)
        {
            for (var round = 0; round < 2; round++)
            {
                foreach (var count in new[] { 128, 512 })
                {
                    await MeasureAsync("harness", count).ConfigureAwait(false);
                    await MeasureAsync("rpc", count).ConfigureAwait(false);
                }
            }
        }
        else
        {
            await MeasureAsync("rpc", TimedCalls).ConfigureAwait(false);
        }

        activity?.DetachAndVerify();
        using var report = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(report, new
        {
            schemaVersion = 1,
            featureProfile = profile,
            mode,
            shape = "prepared-generated-unary-int32-to-int32",
            transport = "tcp-loopback-same-process",
            runtimeProfile = "Balanced",
            configuration = "Release",
            runtimePatch = Environment.Version.ToString(),
            jit = true,
            concurrency = 1,
            physicalSession = observed.PhysicalSessionId,
            accounting = "client-server-process-total",
            invocation = matched ? "idempotent-int32" : retry ? "idempotent-retry" : "typed-response",
            frequency = Stopwatch.Frequency,
            activation,
            samples
        }, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        }).ConfigureAwait(false);

        ValueTask<int> InvokeAsync(int key) => retry || matched ? rpc.RetryAsync(key) : rpc.TypedAsync(key);

        // Real configured timeout, no typed hook or ambient Current dependency.
        // The service does not finish until the caller has observed DeadlineExceeded.
        async Task VerifyDeadlineAsync()
        {
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.DeadlineGate = gate;
            try
            {
                await rpc.RetryAsync(RpcUnaryFeatureProbe.DeadlineCanary).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                throw new InvalidOperationException("A held deadline canary returned successfully.");
            }
            catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.DeadlineExceeded)
            {
                if (!service.HeldHandlerEntered || service.Attempts != attempts + 1 ||
                    service.Unavailable != unavailable || gate.Task.IsCompleted)
                    throw new InvalidOperationException("Deadline canary did not hold a single live handler.");
            }
            finally
            {
                gate.TrySetResult(RpcUnaryFeatureProbe.DeadlineCanary);
            }
            WaitUntilDrained();
            service.DeadlineGate = null;
        }

        bool DeadlineMatches(long? remaining) =>
            typed && deadline ? remaining is > 0 && remaining <= TimeSpan.FromSeconds(5).Ticks : remaining is null;

        void CheckResult(int key, int result)
        {
            if (result != (typed ? (key + ServerOffset) * ClientMultiplier : key))
                throw new InvalidOperationException("Unexpected prepared Unary response or middleware transformation.");
        }

        void WaitUntilDrained()
        {
            var start = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (true)
            {
                if (client.ReadyConnectionCount != 1 || !clientConnection.CanAcceptCalls ||
                    !selector.TryGetConnection(out var currentClient) || !ReferenceEquals(currentClient, clientConnection) ||
                    !registry.TryGetValue(serverConnection.Session.Id, out var currentServer) ||
                    !ReferenceEquals(currentServer, serverConnection) || !serverConnection.Session.CanAcceptCalls)
                    throw new InvalidOperationException("Original Unary feature Session changed.");
                if (((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
                    clientConnection.ActiveCallCount == 0 && clientConnection.CallAdmissionReservationCount == 0 &&
                    clientConnection.Session.QueuedSendBytes == 0 && clientConnection.Session.HasPendingSendPumpIdleWait &&
                    server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
                    serverConnection.ActiveCalls == 0 && serverConnection.CallCancellations.Count == 0 &&
                    serverConnection.PreparedBindings.Snapshot().Users == 0 &&
                    serverConnection.Session.QueuedSendBytes == 0 && serverConnection.Session.HasPendingSendPumpIdleWait)
                    return;
                if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
                    throw new TimeoutException("The original Unary feature Session did not drain.");
                spin.SpinOnce();
            }
        }

        async Task MeasureAsync(string kind, int count)
        {
            WaitUntilDrained();
            var beforeMeter = meter?.Capture() ?? default;
            var beforeActivity = activity?.Capture() ?? default;
            var beforeAttempts = service.Attempts;
            var beforeUnavailable = service.Unavailable;
            var beforeKeys = service.VerifiedKeys;
            var beforeClient = clientHook?.Hits ?? 0;
            var beforeServer = serverHook?.Hits ?? 0;
            var latencies = allocation ? null : new long[count];
            var allocStart = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
            var cpuStart = allocation ? 0 : process.TotalProcessorTime.Ticks;
            var tickStart = allocation ? 0 : Stopwatch.GetTimestamp();
            var completed = 0;
            var failed = 0;
            if (kind == "rpc")
            {
                for (var i = 0; i < count; i++)
                {
                    var key = ++nextKey;
                    var next = latencies is null ? 0 : Stopwatch.GetTimestamp();
                    try
                    {
                        CheckResult(key, await InvokeAsync(key).ConfigureAwait(false));
                    }
                    catch (SharpLinkException ex) when (exhausted && ex.Code == SharpLinkErrorCode.Unavailable)
                    {
                        failed++;
                        continue;
                    }
                    if (latencies is not null)
                        latencies[i] = Stopwatch.GetTimestamp() - next;
                    completed++;
                }
            }
            else
            {
                for (var i = 0; i < count; i++)
                    GC.KeepAlive(rpc);
            }
            var allocLogical = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
            var elapsedTicks = allocation ? 0 : Stopwatch.GetTimestamp() - tickStart;
            var cpuTicks = allocation ? 0 : process.TotalProcessorTime.Ticks - cpuStart;
            WaitUntilDrained();
            var allocDrained = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
            var attempts = service.Attempts - beforeAttempts;
            var unavailable = service.Unavailable - beforeUnavailable;
            var logical = kind == "rpc" ? count : 0;
            var expectedFailures = exhausted ? 2 * logical :
                scenario is Scenario.RetryOnce or Scenario.Recovered ? logical : 0;
            if (completed != (exhausted ? 0 : logical) || completed + failed != logical ||
                attempts != completed + expectedFailures || unavailable != expectedFailures ||
                service.Attempts < beforeAttempts)
                throw new InvalidOperationException("Unary feature physical handler counts failed for the sampled window.");
            var receipt = meter?.Capture().Since(beforeMeter);
            var activityReceipt = activity?.VerifyWindow(beforeActivity, logical);
            if (meter is not null && (!meter.IsValidMode(activity) || !(secondAttempt
                ? receipt!.Value.MatchesRetry(logical, completed)
                : receipt!.Value.Matches(meterEnabled ? completed : 0))))
                throw new InvalidOperationException("Unary Meter mode or exact event counts did not match: " + receipt);
            RetryOutcome? outcome = null;
            if (combined)
            {
                var keys = service.VerifiedKeys - beforeKeys;
                var clientHits = clientHook!.Hits - beforeClient;
                var serverHits = serverHook!.Hits - beforeServer;
                if (keys != logical || clientHits != completed || serverHits != completed)
                    throw new InvalidOperationException("Retry key counts or typed success hook totals differ.");
                outcome = new(logical, failed, keys, clientHits, serverHits);
            }
            samples.Add(new(kind, count, completed, attempts, unavailable, true,
                allocStart, allocLogical, allocDrained, elapsedTicks, cpuTicks, latencies, receipt, outcome, activityReceipt));
        }
    }

    private sealed class TypedResponse(bool serverSide, bool countHits) : ISharpLinkResponseInterceptor<int>
    {
        private int _canaryHits;
        private int _hits;
        internal int Hits => Volatile.Read(ref _hits);
        private long _remaining = long.MinValue;
        internal int CanaryHits => Volatile.Read(ref _canaryHits);
        internal long? CanaryDeadlineTicks => Interlocked.Read(ref _remaining) is var value &&
            value != long.MinValue ? value : null;

        public int OnResponse(int response, SharpLinkUnaryCallContext context)
        {
            if (countHits)
                Interlocked.Increment(ref _hits);
            if (response == RpcUnaryFeatureProbe.Canary + (serverSide ? 0 : ServerOffset))
            {
                var deadline = context.GetRemainingDeadline();
                Interlocked.Exchange(ref _remaining, deadline?.Ticks ?? long.MinValue);
                Interlocked.Increment(ref _canaryHits);
            }
            return serverSide ? response + ServerOffset : response * ClientMultiplier;
        }
    }

    private enum Scenario { Typed, TypedDeadline, RetryFirst, RetryOnce, Off, Deadline, Combined, Recovered, Exhausted }
    private sealed record Activation(int Attempts, int Unavailable, int ClientTypedHits, int ServerTypedHits,
        long? ClientCanaryDeadlineTicks, long? ServerCanaryDeadlineTicks, bool SameSessionDrained,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HeldHandlerResult);
    private sealed record RetryOutcome(int LogicalTerminals, int FailedUnavailable, int VerifiedKeys,
        int ClientTypedHits, int ServerTypedHits);
    private sealed record Sample(string Kind, int Requested, int LogicalCompleted, int Attempts, int Unavailable,
        bool SameSessionDrained, long StartAllocatedBytes, long LogicalAllocatedBytes, long DrainedAllocatedBytes,
        long ElapsedTicks, long CpuTicks, long[]? LatencyTicks,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RpcMeterReceipt? MeterReceipt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RetryOutcome? RetryOutcome,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RpcRetryActivityReceipt? ActivityReceipt);
}
