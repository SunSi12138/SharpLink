using System;
using System.Buffers;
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
using SharpLink.Compression.Zstd;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IFeatureAdmissionUnary : IService
{
    [NonCancellable]
    ValueTask<int> RunAsync(int key);
}

[RpcService]
public sealed class FeatureAdmissionUnaryService : IFeatureAdmissionUnary
{
    private Hold? _hold;
    private int _ordinaryEntries;

    internal int OrdinaryEntries => Volatile.Read(ref _ordinaryEntries);

    internal Hold Arm()
    {
        var hold = new Hold();
        if (Interlocked.CompareExchange(ref _hold, hold, null) is not null)
            throw new InvalidOperationException("Overlapping admission holders.");
        return hold;
    }

    internal void Release(Hold hold)
    {
        Interlocked.CompareExchange(ref _hold, null, hold);
        hold.Proceed.TrySetResult();
    }

    public ValueTask<int> RunAsync(int key)
    {
        if (key >= 0)
        {
            Interlocked.Increment(ref _ordinaryEntries);
            return new(key);
        }
        var hold = Volatile.Read(ref _hold) ?? throw new InvalidOperationException("Missing admission holder.");
        return WaitForReleaseAsync(hold, key);
    }

    private static async ValueTask<int> WaitForReleaseAsync(Hold hold, int key)
    {
        hold.Entered.SetResult();
        await hold.Proceed.Task.ConfigureAwait(false);
        return key;
    }

    internal sealed class Hold
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

[RpcContract]
public interface IFeatureMetadataEcho : IService
{
    [NonCancellable]
    ValueTask<byte[]> EchoBytesAsync(byte[] value, SharpLinkCallContextValue context = default);
}

[RpcService]
public sealed class FeatureMetadataEchoService : IFeatureMetadataEcho
{
    private int _calls, _absent, _single, _multiple;

    internal int Absent => Volatile.Read(ref _absent);
    internal int Single => Volatile.Read(ref _single);
    internal int Multiple => Volatile.Read(ref _multiple);

    // Independent c1 receiver: empty, A, A, B, B, empty; then AABB continuously.
    // Check both repeated values and transitions, not just the total number of entries.
    public ValueTask<byte[]> EchoBytesAsync(byte[] value, SharpLinkCallContextValue context = default)
    {
        var index = Interlocked.Increment(ref _calls) - 1;
        var entries = context.Metadata;
        if (index is 0 or 5)
        {
            if (entries is not null)
                throw new InvalidOperationException("Metadata leaked into the empty control.");
            Interlocked.Increment(ref _absent);
        }
        else if (((index - (index < 5 ? 1 : 6)) & 2) == 0)
        {
            if (entries is not { Count: 1 } || entries[0].Key != "label" || entries[0].Value != "a")
                throw new InvalidOperationException("Missing or stale single-entry metadata.");
            Interlocked.Increment(ref _single);
        }
        else
        {
            if (entries is not { Count: 2 } || entries[0].Key != "label" || entries[0].Value != "b" ||
                entries[1].Key != "region" || entries[1].Value != "east")
                throw new InvalidOperationException("Missing, stale or reordered multi-entry metadata.");
            Interlocked.Increment(ref _multiple);
        }
        return new(value);
    }
}

internal static class RpcAdmissionCompressionFeatureRunner
{
    private const int ZstdBytes = 8192;
    private const int CompressThreshold = 256;
    private const int RawThreshold = 16 * 1024;
    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(5);

    internal static Task RunAsync(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Build Release before running the feature matrix.");
#else
        if (args is ["timeout-self-test"] && Environment.Version.Major == 10 && RuntimeFeature.IsDynamicCodeCompiled)
            return ExerciseProfileAsync("timeout-self-test", "tcp-unary-admission-queued", "").WaitAsync(TimeSpan.FromSeconds(30));
        if (args is not [("allocation" or "performance"), var profile, var path] ||
            Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new ArgumentException("Expected Admission/Compression feature mode, profile, and report on .NET 10 JIT.");
        return ExerciseProfileAsync(args[0], profile, path).WaitAsync(TimeSpan.FromSeconds(60));
#endif
    }

    private static async Task ExerciseProfileAsync(string mode, string profile, string path)
    {
        var scenario = profile switch
        {
            "tcp-unary-admission-immediate" => Scenario.AdmissionImmediate,
            "tcp-unary-admission-queued" => Scenario.AdmissionQueued,
            "tcp-unary-admission-queue-full" => Scenario.AdmissionQueueFull,
            "tcp-unary-zstd-below-threshold" => Scenario.ZstdBelow,
            "tcp-unary-zstd-compressed" => Scenario.ZstdCompressed,
            "tcp-unary-metadata-zstd-below-threshold" => Scenario.MetadataBelow,
            "tcp-unary-metadata-zstd-compressed" => Scenario.MetadataCompressed,
            _ => throw new ArgumentException("Invalid Admission/Compression feature profile.")
        };
        var full = scenario == Scenario.AdmissionQueueFull;
        if (full && mode != "allocation")
            throw new ArgumentException("Full admission queue evidence is allocation-only.");
        var queued = full || scenario == Scenario.AdmissionQueued;
        var admission = queued || scenario == Scenario.AdmissionImmediate;
        var compressed = scenario is Scenario.ZstdCompressed or Scenario.MetadataCompressed;
        var metadata = scenario is Scenario.MetadataBelow or Scenario.MetadataCompressed
            ? new FeatureMetadataEchoService() : null;
        var allocation = mode == "allocation";
        var service = admission ? new FeatureAdmissionUnaryService() : null;
        var clientProvider = admission ? null : new ProbeZstdProvider();
        var serverProvider = admission ? null : new ProbeZstdProvider();
        var payload = admission ? null : Enumerable.Range(0, ZstdBytes).Select(i => (byte)(i & 15)).ToArray();
        var sb = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        var port = ((IPEndPoint)sb.Transport!.LocalEndPoint!).Port;
        var cb = SharpLinkClientBuilder.Create().UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .DisableRequestTimeout();
        if (service is not null)
        {
            sb.ReplaceService<IFeatureAdmissionUnary>(service);
            sb.UseAdmissionControl(options =>
            {
                options.Global.UseConcurrency(1);
                options.MaxQueuedCalls = 1;
                options.MaxQueuedBytes = 64 * 1024;
                options.MaxQueueDelay = TimeSpan.FromSeconds(10);
            });
        }
        else
        {
            if (metadata is null)
                sb.ReplaceService<IBenchmarkRpc>(new BenchmarkRpcService());
            else
                sb.ReplaceService<IFeatureMetadataEcho>(metadata);
            cb.UseRuntime(options => options.Compression.Providers.Add(clientProvider!));
            sb.UseRuntime(options => options.Compression.Providers.Add(serverProvider!));
        }

        await using var server = (SharpLinkServer)sb.Build();
        await using var client = (SharpLinkClient)cb.Build();
        if (!admission)
        {
            client.UpdateRequestCompressionPolicy(new SharpLinkCompressionSendPolicy
            {
                MinimumPayloadBytes = compressed ? CompressThreshold : RawThreshold
            }).RequirePublished();
            server.UpdateResponseCompressionPolicy(new SharpLinkCompressionSendPolicy { Enabled = false }).RequirePublished();
        }
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.StartAsync(startup.Token).ConfigureAwait(false);
        await client.ConnectAsync(startup.Token).ConfigureAwait(false);
        var admissionRpc = admission
            ? await BenchmarkEnvironment.PrepareServiceAsync<IFeatureAdmissionUnary>(client, startup.Token).ConfigureAwait(false)
            : null;
        var compressionRpc = admission || metadata is not null
            ? null
            : await BenchmarkEnvironment.PrepareServiceAsync<IBenchmarkRpc>(client, startup.Token).ConfigureAwait(false);
        IFeatureMetadataEcho? empty = null;
        IFeatureMetadataEcho[]? pattern = null;
        if (metadata is not null)
        {
            // Prepare immutable proxy snapshots before activation, warmup and all measurement windows.
            empty = await PrepareAsync(null).ConfigureAwait(false);
            var a = await PrepareAsync(new SharpLinkMetadata(new KeyValuePair<string, string>("label", "a"))).ConfigureAwait(false);
            var b = await PrepareAsync(new SharpLinkMetadata(new KeyValuePair<string, string>("label", "b"),
                new KeyValuePair<string, string>("region", "east"))).ConfigureAwait(false);
            pattern = [a, a, b, b];

            async ValueTask<IFeatureMetadataEcho> PrepareAsync(SharpLinkMetadata? entries)
            {
                var proxy = client.CreateProxy<IFeatureMetadataEcho>(new RpcProxyOptions { Metadata = entries });
                await proxy.PrepareAsync(s_deadline, startup.Token).ConfigureAwait(false);
                return proxy.Service;
            }
        }
        startup.Dispose();
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var originalClient) || selector.ObservedSession is not { } observed)
            throw new InvalidOperationException("No prepared feature Session.");
        var registry = typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry ?? throw new InvalidOperationException("No server connection registry.");
        var originalServer = registry.SnapshotActive().Single();
        if (observed.PhysicalSessionId == Guid.Empty || observed.PhysicalSessionId != originalServer.VersionSessionIdentity ||
            !originalClient.Session.IsPlainTcp || !originalServer.Session.IsPlainTcp)
            throw new InvalidOperationException("Feature smoke did not use the same original TCP Session.");
        if (!admission && (originalClient.Session.CompressionProfile != SharpLinkZstdCompressionProvider.Profile ||
                           originalServer.Session.CompressionProfile != SharpLinkZstdCompressionProvider.Profile))
            throw new InvalidOperationException("Both original Sessions must negotiate real Zstd even below threshold.");
        var kernel = admission
            ? server.AdmissionStateKernelForTests ?? throw new InvalidOperationException("No product admission kernel.")
            : null;
        var concurrencyState = admission
            ? server.CurrentAdmissionProgramForTests?.Controller.GlobalConcurrencyStateForTests
                ?? throw new InvalidOperationException("No native global concurrency limiter.")
            : null;

        var next = 0;
        if (mode == "timeout-self-test")
        {
            var timedOut = false;
            try { _ = await DoQueuedAsync(++next, time: false, forceTimeoutTest: true).ConfigureAwait(false); }
            catch (ExpectedAdmissionTimeout) { timedOut = true; }
            if (!timedOut)
                throw new InvalidOperationException("The real held follower did not exercise timeout cleanup.");
            WaitUntilDrained();
            if (await admissionRpc!.RunAsync(++next).AsTask().WaitAsync(s_deadline).ConfigureAwait(false) != next)
                throw new InvalidOperationException("The original admission Session did not recover after timeout.");
            WaitUntilDrained();
            Console.WriteLine("RPC_FEATURE_ADMISSION_TIMEOUT_SAME_SESSION_DRAINED");
            return;
        }

        var queueProof = 0;
        if (queued)
        {
            _ = await DoQueuedAsync(++next, time: false).ConfigureAwait(false);
            queueProof = 1;
        }
        else if (admission)
        {
            var hold = service!.Arm();
            var active = admissionRpc!.RunAsync(-(++next)).AsTask();
            try
            {
                await hold.Entered.Task.WaitAsync(s_deadline).ConfigureAwait(false);
                if (kernel!.ActivePermits != 1 || kernel.QueuedCalls != 0 ||
                    concurrencyState!.WaitingCount != 0 || active.IsCompleted)
                    throw new InvalidOperationException("Immediate admission canary did not acquire the actual kernel permit.");
            }
            finally { service.Release(hold); }
            if (await active.WaitAsync(s_deadline).ConfigureAwait(false) != -next)
                throw new InvalidOperationException("Admission canary returned the wrong key.");
        }
        else
        {
            clientProvider!.Capture = serverProvider!.Capture = true;
            if (metadata is null)
            {
                try { await EchoAsync().ConfigureAwait(false); }
                finally { clientProvider.Capture = serverProvider.Capture = false; }
            }
            else
            {
                await EchoMetadataAsync(empty!).ConfigureAwait(false);
                foreach (var proxy in pattern!)
                    await EchoMetadataAsync(proxy).ConfigureAwait(false);
                await EchoMetadataAsync(empty!).ConfigureAwait(false);
                // Keep capture enabled: each window has its own provider delta.
            }
            var expected = compressed ? (metadata is null ? 1 : 6) : 0;
            if (clientProvider.Attempts != expected || clientProvider.CompletedCompress != expected ||
                serverProvider.Decoded != expected || clientProvider.Decoded != 0 || serverProvider.Attempts != 0)
                throw new InvalidOperationException("Requested Zstd branch was not confirmed by the actual provider and peer decode.");
        }
        WaitUntilDrained();
        var activation = new Activation(true, admission ? 1 : 0, queueProof, queueProof,
            admission ? null : SharpLinkZstdCompressionProvider.Profile,
            admission ? 0 : ZstdBytes, admission ? 0 : compressed ? CompressThreshold : RawThreshold,
            clientProvider?.Attempts ?? 0, clientProvider?.CompletedCompress ?? 0, serverProvider?.Decoded ?? 0,
            serverProvider?.Attempts ?? 0, clientProvider?.Decoded ?? 0,
            metadata is null ? null : VerifyMetadata(default, 6, absent: 2));

        if (full)
            _ = await FullWindowAsync("rpc", 8).ConfigureAwait(false);
        else
            for (var i = 0; i < (queued ? 12 : 64); i++)
                _ = await PerformAsync(time: false).ConfigureAwait(false);
        WaitUntilDrained();

        using var process = Process.GetCurrentProcess();
        var rows = new List<Sample>();
        List<FullWindow>? fullRows = null;
        if (full)
        {
            fullRows = new();
            foreach (var count in new[] { 16, 64, 64, 16 })
            {
                fullRows.Add(await FullWindowAsync("harness", count).ConfigureAwait(false));
                fullRows.Add(await FullWindowAsync("rpc", count).ConfigureAwait(false));
            }
        }
        else if (allocation)
        {
            for (var round = 0; round < 2; round++)
            {
                foreach (var count in queued ? new[] { 16, 64 } : new[] { 64, 256 })
                {
                    await MeasureAsync("harness", count).ConfigureAwait(false);
                    await MeasureAsync("rpc", count).ConfigureAwait(false);
                }
            }
        }
        else
        {
            await MeasureAsync("rpc", queued ? 128 : 512).ConfigureAwait(false);
        }
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, new
        {
            schemaVersion = 1,
            featureProfile = profile,
            mode,
            shape = admission ? "prepared-unary-int32-admission" : metadata is null
                ? "prepared-unary-bytes8192-zstd-request" : "prepared-unary-bytes8192-metadata-zstd-request",
            transport = "tcp-loopback-same-process",
            runtimeProfile = "Balanced",
            configuration = "Release",
            runtimePatch = Environment.Version.ToString(),
            jit = true,
            concurrency = full ? 3 : queued ? 2 : 1,
            physicalSession = observed.PhysicalSessionId,
            accounting = "client-server-process-total",
            latencyKind = full ? "not-timed" : queued ? "queued-follower" : "rpc-caller",
            frequency = Stopwatch.Frequency,
            activation,
            samples = (object?)fullRows ?? rows
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }).ConfigureAwait(false);

        async ValueTask<long> PerformAsync(bool time)
        {
            var key = ++next;
            if (kernel is not null)
                WaitForUnusedPermit(kernel);
            if (queued)
                return await DoQueuedAsync(key, time).ConfigureAwait(false);
            var start = time ? Stopwatch.GetTimestamp() : 0;
            if (admission)
            {
                if (await admissionRpc!.RunAsync(key).ConfigureAwait(false) != key)
                    throw new InvalidOperationException("Immediate admission returned the wrong key.");
            }
            else if (pattern is not null)
            {
                await EchoMetadataAsync(pattern[(key - 1) & 3]).ConfigureAwait(false);
            }
            else
            {
                await EchoAsync().ConfigureAwait(false);
            }
            return time ? Stopwatch.GetTimestamp() - start : 0;
        }

        async ValueTask EchoAsync()
        {
            var reply = await compressionRpc!.EchoBytesAsync(payload!).ConfigureAwait(false);
            if (!payload.AsSpan().SequenceEqual(reply))
                throw new InvalidOperationException("Zstd RPC did not echo the exact bytes.");
        }

        async ValueTask EchoMetadataAsync(IFeatureMetadataEcho proxy)
        {
            var reply = await proxy.EchoBytesAsync(payload!).ConfigureAwait(false);
            if (!payload.AsSpan().SequenceEqual(reply))
                throw new InvalidOperationException("Metadata/Zstd RPC did not echo the exact bytes.");
        }

        MetadataReceipt CaptureMetadata() => new(metadata!.Absent, metadata.Single, metadata.Multiple,
            clientProvider!.Attempts, clientProvider.CompletedCompress, serverProvider!.Decoded,
            serverProvider.Attempts, clientProvider.Decoded);

        MetadataReceipt VerifyMetadata(MetadataReceipt before, int calls, int absent)
        {
            var receipt = CaptureMetadata().Since(before);
            var pairs = (calls - absent) / 2;
            var zipped = compressed ? calls : 0;
            if (receipt != new MetadataReceipt(absent, pairs, pairs, zipped, zipped, zipped, 0, 0))
                throw new InvalidOperationException("Wrong server metadata or provider counts: " + receipt);
            return receipt;
        }

        async Task<FullWindow> FullWindowAsync(string kind, int count)
        {
            WaitUntilDrained();
            var row = new FullWindow(kind, count);
            var entries = service!.OrdinaryEntries;
            row.SetupStart = GC.GetTotalAllocatedBytes(true);
            _ = await DoQueuedAsync(++next, time: false, window: row).ConfigureAwait(false);
            WaitUntilDrained();
            row.PairDrained = GC.GetTotalAllocatedBytes(true);
            row.FollowerEntries = service.OrdinaryEntries - entries;
            var recovery = ++next;
            if (row.FollowerEntries != 1 ||
                await admissionRpc!.RunAsync(recovery).AsTask().WaitAsync(s_deadline).ConfigureAwait(false) != recovery)
                throw new InvalidOperationException("Admission pair or recovery failed after saturation.");
            WaitUntilDrained();
            row.RecoveryDrained = GC.GetTotalAllocatedBytes(true);
            row.RecoveryEntries = service.OrdinaryEntries - entries - row.FollowerEntries;
            if (row.RecoveryEntries != 1)
                throw new InvalidOperationException("Expected exactly one recovery call.");
            row.SameSessionDrained = true;
            return row;
        }

        async ValueTask<long> DoQueuedAsync(int key, bool time, bool forceTimeoutTest = false, FullWindow? window = null)
        {
            var hold = service!.Arm();
            Task<int>? holder = null;
            Task<int>? follower = null;
            var limiter = concurrencyState!;
            var admissionKernel = kernel!;
            try
            {
                holder = admissionRpc!.RunAsync(-key).AsTask();
                await hold.Entered.Task.WaitAsync(s_deadline).ConfigureAwait(false);
                var before = service.OrdinaryEntries;
                var timing = time ? Stopwatch.GetTimestamp() : 0;
                follower = admissionRpc.RunAsync(key).AsTask();
                var start = Stopwatch.GetTimestamp();
                // A budget reservation precedes native acquisition and may otherwise complete inline.
                while ((!HasQueueCharge() || limiter.WaitingCount != 1) && !follower.IsCompleted)
                {
                    if (Stopwatch.GetElapsedTime(start) > s_deadline)
                        throw new TimeoutException("The follower did not reach the native concurrency wait queue.");
                    await Task.Delay(1).ConfigureAwait(false);
                }
                if (!SameSession() || holder.IsCompleted || follower.IsCompleted || service.OrdinaryEntries != before ||
                    !HasQueueCharge() || limiter.WaitingCount != 1 || admissionKernel.ActivePermits != 1)
                    throw new InvalidOperationException("The original follower did not enter the native concurrency wait queue.");
                if (window is not null)
                {
                    window.Before = HeldState();
                    window.RejectionStart = GC.GetTotalAllocatedBytes(true);
                    for (var i = 0; i < window.RequestedIterations; i++)
                    {
                        if (window.Kind == "harness")
                        {
                            GC.KeepAlive(client);
                            continue;
                        }
                        var requestKey = ++next;
                        if (i == 0)
                            window.FirstKey = requestKey;
                        window.LastKey = requestKey;
                        try
                        {
                            _ = await admissionRpc.RunAsync(requestKey).ConfigureAwait(false);
                            throw new InvalidOperationException("A full admission queue accepted a new call.");
                        }
                        catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.ResourceExhausted &&
                            ex.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue &&
                            ex.Message == "Server admission rejected the call (admission_queue; queue/queue_count).")
                        {
                            window.WireCode = ex.Code;
                            window.WireDetail = ex.DetailCode;
                            window.WireMessage = ex.Message;
                            window.Rejected++;
                        }
                    }
                    window.LogicalEnd = GC.GetTotalAllocatedBytes(true);
                    window.After = HeldState();
                    window.HeldEnd = GC.GetTotalAllocatedBytes(true);
                    window.BusinessEntries = service.OrdinaryEntries - before;
                    if (window.Before != window.After || window.BusinessEntries != 0 ||
                        window.Rejected != (window.Kind == "rpc" ? window.RequestedIterations : 0))
                        throw new InvalidOperationException("The rejected calls disturbed the held pair.");

                    QueueState HeldState()
                    {
                        var began = Stopwatch.GetTimestamp();
                        var spin = new SpinWait();
                        while (SameSession() && !holder.IsCompleted && !follower.IsCompleted &&
                            admissionKernel.ActivePermits == 1 && HasQueueCharge() && limiter.WaitingCount == 1)
                        {
                            if (originalClient.PendingCalls.ActiveCount == 2 &&
                                originalClient.Session.QueuedSendBytes == 0 && originalClient.Session.HasPendingSendPumpIdleWait &&
                                originalServer.Session.QueuedSendBytes == 0 && originalServer.Session.HasPendingSendPumpIdleWait)
                                return new(admissionKernel.ActivePermits, admissionKernel.QueuedCalls,
                                    admissionKernel.QueuedBytes, limiter.WaitingCount, originalClient.PendingCalls.ActiveCount);
                            if (Stopwatch.GetElapsedTime(began) > s_deadline)
                                throw new TimeoutException("The saturated admission Session did not settle.");
                            spin.SpinOnce();
                        }
                        throw new InvalidOperationException("Lost original holder, follower or queue charge.");
                    }
                }
                if (forceTimeoutTest)
                {
                    try { _ = await follower.WaitAsync(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false); }
                    catch (TimeoutException failure) { throw new ExpectedAdmissionTimeout(failure); }
                    throw new InvalidOperationException("The held follower completed before its timeout without a permit.");
                }
                service.Release(hold);
                if (await follower.WaitAsync(s_deadline).ConfigureAwait(false) != key)
                    throw new InvalidOperationException("Released admission follower returned the wrong key.");
                var ticks = time ? Stopwatch.GetTimestamp() - timing : 0;
                if (await holder.WaitAsync(s_deadline).ConfigureAwait(false) != -key ||
                    service.OrdinaryEntries != before + 1)
                    throw new InvalidOperationException("The admission pair did not finish exactly two calls.");
                return ticks;
            }
            catch
            {
                service.Release(hold);
                await ObserveFailureCleanupAsync(holder).ConfigureAwait(false);
                await ObserveFailureCleanupAsync(follower).ConfigureAwait(false);
                throw;
            }
            finally { service.Release(hold); }

            bool HasQueueCharge() => admissionKernel.QueuedCalls == 1 && admissionKernel.QueuedBytes > 0;
        }

        static void WaitForUnusedPermit(AdmissionStateKernel admissionKernel)
        {
            var start = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (admissionKernel.ActivePermits != 0 || admissionKernel.QueuedCalls != 0)
            {
                if (Stopwatch.GetElapsedTime(start) >= s_deadline)
                    throw new TimeoutException("The previous admission permit did not return.");
                spin.SpinOnce();
            }
        }

        async Task MeasureAsync(string kind, int count)
        {
            WaitUntilDrained();
            var before = metadata is null ? default : CaptureMetadata();
            var latencies = allocation ? null : new long[count];
            var bytesStart = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
            var cpuStart = allocation ? 0 : process.TotalProcessorTime.Ticks;
            var start = allocation ? 0 : Stopwatch.GetTimestamp();
            var completed = 0;
            if (kind == "rpc")
            {
                for (var i = 0; i < count; i++)
                {
                    var caller = await PerformAsync(time: latencies is not null).ConfigureAwait(false);
                    if (latencies is not null)
                        latencies[i] = caller;
                    completed++;
                }
            }
            else
            {
                for (var i = 0; i < count; i++)
                    GC.KeepAlive(client);
            }
            var bytesLogical = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
            var elapsed = allocation ? 0 : Stopwatch.GetTimestamp() - start;
            var cpu = allocation ? 0 : process.TotalProcessorTime.Ticks - cpuStart;
            WaitUntilDrained();
            var bytesDrained = allocation ? GC.GetTotalAllocatedBytes(true) : 0;
            rows.Add(new(kind, count, completed, queued ? 2 * completed : completed, queued ? completed : 0,
                true, bytesStart, bytesLogical, bytesDrained, elapsed, cpu, latencies,
                metadata is null ? null : VerifyMetadata(before, completed, absent: 0)));
        }

        bool SameSession() => client.ReadyConnectionCount == 1 && originalClient.CanAcceptCalls &&
            selector.TryGetConnection(out var c) && ReferenceEquals(c, originalClient) &&
            registry.TryGetValue(originalServer.Session.Id, out var s) && ReferenceEquals(s, originalServer) &&
            originalServer.Session.CanAcceptCalls;

        void WaitUntilDrained()
        {
            var start = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (SameSession())
            {
                if (((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
                    originalClient.ActiveCallCount == 0 && originalClient.CallAdmissionReservationCount == 0 &&
                    originalClient.Session.QueuedSendBytes == 0 && originalClient.Session.HasPendingSendPumpIdleWait &&
                    server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
                    originalServer.ActiveCalls == 0 && originalServer.CallCancellations.Count == 0 &&
                    originalServer.PreparedBindings.Snapshot().Users == 0 &&
                    originalServer.Session.QueuedSendBytes == 0 && originalServer.Session.HasPendingSendPumpIdleWait &&
                    (kernel is null || kernel.ActivePermits == 0 && kernel.QueuedCalls == 0 && kernel.QueuedBytes == 0 &&
                        concurrencyState!.WaitingCount == 0))
                    return;
                if (Stopwatch.GetElapsedTime(start) >= s_deadline)
                    throw new TimeoutException("The original feature Session did not drain its work and owners.");
                spin.SpinOnce();
            }
            throw new InvalidOperationException("The original feature Session changed.");
        }
    }

    private static async Task ObserveFailureCleanupAsync(Task<int>? task)
    {
        if (task is null)
            return;
        try { await task.WaitAsync(s_deadline).ConfigureAwait(false); }
        catch (Exception) { /* The original fixture failure is reported after gate release. */ }
    }

    private sealed class ProbeZstdProvider : ISharpLinkCompressionProvider
    {
        private readonly SharpLinkZstdCompressionProvider _inner = new();
        private int _attempts;
        private int _completed;
        private int _decoded;
        internal volatile bool Capture;
        internal int Attempts => Volatile.Read(ref _attempts);
        internal int CompletedCompress => Volatile.Read(ref _completed);
        internal int Decoded => Volatile.Read(ref _decoded);
        public string WireProfile => _inner.WireProfile;

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output,
            int maxOutputBytes, CancellationToken cancellationToken = default)
        {
            var capture = Capture;
            if (capture)
                Interlocked.Increment(ref _attempts);
            var accepted = _inner.TryCompress(input, output, maxOutputBytes, cancellationToken);
            if (capture && accepted)
                Interlocked.Increment(ref _completed);
            return accepted;
        }

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output,
            int maxOutputBytes, CancellationToken cancellationToken = default)
        {
            _inner.Decompress(input, output, maxOutputBytes, cancellationToken);
            if (Capture)
                Interlocked.Increment(ref _decoded);
        }
    }

    private sealed class ExpectedAdmissionTimeout(TimeoutException cause)
        : TimeoutException("Confirmed held admission follower timeout.", cause);

    private enum Scenario
    {
        AdmissionImmediate, AdmissionQueued, AdmissionQueueFull, ZstdBelow, ZstdCompressed, MetadataBelow, MetadataCompressed
    }

    private readonly record struct MetadataReceipt(int Absent, int Single, int Multiple, int ClientCompressAttempts,
        int ClientCompressProduced, int ServerDecoded, int ServerCompressAttempts, int ClientDecoded)
    {
        internal MetadataReceipt Since(MetadataReceipt before) => new(Absent - before.Absent, Single - before.Single,
            Multiple - before.Multiple, ClientCompressAttempts - before.ClientCompressAttempts,
            ClientCompressProduced - before.ClientCompressProduced, ServerDecoded - before.ServerDecoded,
            ServerCompressAttempts - before.ServerCompressAttempts, ClientDecoded - before.ClientDecoded);
    }

    private readonly record struct QueueState(int ActivePermits, int QueuedCalls, long QueuedBytes,
        int NativeWaiters, int PendingCalls);

    // Both original calls stay in flight until HeldEnd. Never charge their release or
    // the extra recovery RPC to a queue rejection.
    private sealed class FullWindow(string kind, int requested)
    {
        public string Kind { get; } = kind;
        public int RequestedIterations { get; } = requested;
        public int FirstKey { get; set; }
        public int LastKey { get; set; }
        public int Rejected { get; set; }
        public SharpLinkErrorCode WireCode { get; set; }
        public ushort WireDetail { get; set; }
        public string? WireMessage { get; set; }
        public int BusinessEntries { get; set; }
        public QueueState Before { get; set; }
        public QueueState After { get; set; }
        public int FollowerEntries { get; set; }
        public int RecoveryEntries { get; set; }
        public bool SameSessionDrained { get; set; }
        public long SetupStart { get; set; }
        public long RejectionStart { get; set; }
        public long LogicalEnd { get; set; }
        public long HeldEnd { get; set; }
        public long PairDrained { get; set; }
        public long RecoveryDrained { get; set; }
    }

    private sealed record Activation(bool SameSessionDrained, int AdmissionPermits, int QueuedFollowers, int NativeWaiters,
        string? Provider, int PayloadBytes, int RequestThreshold, int ClientCompressAttempts,
        int ClientCompressProduced, int ServerDecoded, int ServerCompressAttempts, int ClientDecoded,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetadataReceipt? MetadataReceipt);
    private sealed record Sample(string Kind, int RequestedIterations, int CompletedIterations, int LogicalCompleted,
        int QueuedFollowers, bool SameSessionDrained, long StartAllocatedBytes, long LogicalAllocatedBytes,
        long DrainedAllocatedBytes, long ElapsedTicks, long CpuTicks, long[]? LatencyTicks,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetadataReceipt? MetadataReceipt);
}
