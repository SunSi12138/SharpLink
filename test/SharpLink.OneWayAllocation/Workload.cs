using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTelemetry;
using OpenTelemetry.Trace;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface ILocalModes : IService
{
    [NonCancellable, Idempotent]
    ValueTask<int> RetryAsync(int slot, int value);

    [NonCancellable, Timeout(30)]
    ValueTask<int> ExplicitAsync(int slot, int value);

    [Timeout(0.060)]
    ValueTask<int> ExpireAsync(int slot, CancellationToken token = default);

    ValueTask<int> CancelAsync(int slot, CancellationToken token = default);

    [NonCancellable]
    ValueTask<string> EchoAsync(string value);

    [NonCancellable]
    ValueTask<int> SendSpillAsync(SpillPayload payload);

    [Oneway, NonCancellable]
    ValueTask PublishValueAsync(int value);

    [Oneway, NonCancellable, Timeout(30)]
    ValueTask PublishTimedValueAsync(int value);

    [NonCancellable]
    IAsyncEnumerable<int> DownloadAsync(int count);
}

internal sealed record Shape(string Name)
{
    internal const int C = 8;
    internal bool SharedMemory => OneWay || Name is "shm-add-c1" or "shm-add-c8" or "shm-spill-c1" or "shm-batch-c8";
    internal bool IsBurst => Name is "shm-oneway-timed-burst-c8" or "shm-oneway-timed-burst-c16" or "shm-oneway-timed-burst-c32";
    internal bool OneWay => IsBurst || Name is "shm-oneway-timed" or "shm-oneway-untimed" or "shm-oneway-timed-c8";
    internal bool Spill => Name == "shm-spill-c1";
    internal bool BatchWindow => Name == "shm-batch-c8";
    internal int Concurrency => Name switch
    {
        "shm-oneway-timed-burst-c16" => 16,
        "shm-oneway-timed-burst-c32" => 32,
        "shm-oneway-timed-c8" or "shm-oneway-timed-burst-c8" => 8,
        _ => Name == "shm-add-c1" || Spill || OneWay ? 1 : C
    };
    internal bool IsRetry => Name.StartsWith("retry-", StringComparison.Ordinal) || Name == "combo";
    internal bool IsBuiltIn => Name.Contains("builtin", StringComparison.Ordinal);
    internal bool IsCustom => Name.Contains("custom", StringComparison.Ordinal) || Name == "combo";
    internal bool HasAdmission => Name.EndsWith("-admit", StringComparison.Ordinal);
    internal bool FailFirst => Name.Contains("immediate", StringComparison.Ordinal) || Name.Contains("backoff", StringComparison.Ordinal);
    internal bool Backoff => Name.Contains("backoff", StringComparison.Ordinal);
    internal TimeSpan Delay => Backoff ? TimeSpan.FromMilliseconds(5) : TimeSpan.Zero;
    internal bool IsExpiry => Name == "deadline-expire";
    internal bool IsCancel => Name == "caller-cancel";
    internal bool HasFailure => IsExpiry || IsCancel;
    internal bool Plain => (SharedMemory && !Spill && !OneWay) || Name.StartsWith("plain-", StringComparison.Ordinal) ||
        Name is "meter-only" or "activity-all" or "otel-simple";
    internal bool Explicit => Name == "deadline-explicit";
    internal bool Timed => !BatchWindow && Name is not ("plain-untimed" or "client-next-untimed" or "shm-oneway-untimed");
    internal bool PendingHandler => Name is "plain-pending" or "client-next-pending" or "server-next-pending" or "client-source-pending";
    internal bool ClientInterception => Name.StartsWith("client-", StringComparison.Ordinal) || Name == "combo";
    internal bool ServerInterception => Name.StartsWith("server-", StringComparison.Ordinal) || Name == "combo";
    internal bool ClientSource => Name is "client-source-pending" or "combo";
    internal bool ServerCallback => Name is "server-callback-pending" or "combo";
    internal bool IsMeter => Name is "meter-only" or "combo";
    internal bool IsActivity => Name == "activity-all";
    internal bool IsOtel => Name == "otel-simple";
    internal bool IsPayload => Name == "payload-string-1024";
    internal bool IsStream => Name.StartsWith("stream-", StringComparison.Ordinal);
    internal int ItemCount => Name switch { "stream-empty" => 0, "stream-one" => 1, "stream-eight" => 8, _ => 0 };
    // Hold the total sample count constant between SHM c1 and c8. In particular,
    // the separate tail window must not fall to only two observations beyond p99.9 at c1.
    internal int PerWorker => OneWay ? 524_288 / Concurrency : Spill ? 8192 :
        SharedMemory ? 65_536 / Concurrency : HasFailure ? 64 : Backoff ? 256 : IsStream || IsPayload ? 4096 : 8192;
    internal int WarmPerWorker => Spill ? 4096 :
        SharedMemory ? 32_768 / Concurrency : HasFailure ? 16 : Backoff ? 64 : 4096;
    internal int LatencyPerWorker => OneWay ? 131_072 / Concurrency : Spill ? 16_384 :
        SharedMemory ? 65_536 / Concurrency : HasFailure ? 64 : Backoff ? 256 : 2048;
}

[RpcService]
public sealed class LocalModesService : ILocalModes
{
    private readonly Shape _shape;
    private readonly bool[] _firstFailed = new bool[Shape.C];
    private readonly long[] _firstTime = new long[Shape.C];
    private int _calls, _failedFirst, _backoffSeen, _cancelled, _active, _items, _nonSuccess;
    public LocalModesService() : this(new("plain-timed")) { }
    internal LocalModesService(Shape shape) { _shape = shape; }
    internal ServiceCounts Capture() => new(Volatile.Read(ref _calls), Volatile.Read(ref _failedFirst),
        Volatile.Read(ref _backoffSeen), Volatile.Read(ref _cancelled), Volatile.Read(ref _items),
        Volatile.Read(ref _nonSuccess));
    internal int Active => Volatile.Read(ref _active);

    public ValueTask<int> RetryAsync(int slot, int value)
    {
        Interlocked.Increment(ref _calls);
        if (_shape.FailFirst)
        {
            if (!_firstFailed[slot])
            {
                _firstFailed[slot] = true;
                _firstTime[slot] = Stopwatch.GetTimestamp();
                Interlocked.Increment(ref _failedFirst);
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Local study: first server attempt");
            }
            _firstFailed[slot] = false;
            if (_shape.Backoff && Stopwatch.GetElapsedTime(_firstTime[slot]) >= _shape.Delay)
                Interlocked.Increment(ref _backoffSeen);
        }
        return new(slot + value);
    }

    public ValueTask<int> ExplicitAsync(int slot, int value)
    {
        Interlocked.Increment(ref _calls);
        return new(slot + value);
    }

    public ValueTask<int> ExpireAsync(int slot, CancellationToken token = default) => WaitForCancel(token);
    public ValueTask<int> CancelAsync(int slot, CancellationToken token = default) => WaitForCancel(token);

    private async ValueTask<int> WaitForCancel(CancellationToken token)
    {
        Interlocked.Increment(ref _calls);
        Interlocked.Increment(ref _active);
        try
        {
            if (!token.CanBeCanceled) throw new InvalidOperationException("server token is not cancellable");
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            Interlocked.Increment(ref _nonSuccess);
            return -1;
        }
        catch (OperationCanceledException e) when (e.CancellationToken == token && token.IsCancellationRequested)
        {
            Interlocked.Increment(ref _cancelled);
            throw;
        }
        finally { Interlocked.Decrement(ref _active); }
    }

    public ValueTask<string> EchoAsync(string value)
    {
        Interlocked.Increment(ref _calls);
        return new(value);
    }

    public ValueTask<int> SendSpillAsync(SpillPayload payload)
    {
        Interlocked.Increment(ref _calls);
        return new(payload.Value);
    }

    public ValueTask PublishValueAsync(int value)
    {
        Interlocked.Increment(ref _calls);
        return ValueTask.CompletedTask;
    }

    public ValueTask PublishTimedValueAsync(int value) => PublishValueAsync(value);

    public async IAsyncEnumerable<int> DownloadAsync(int count)
    {
        Interlocked.Increment(ref _calls);
        Interlocked.Increment(ref _active);
        try
        {
            await Task.CompletedTask.ConfigureAwait(false);
            for (var i = 0; i < count; i++)
            {
                Interlocked.Increment(ref _items);
                yield return i;
            }
        }
        finally { Interlocked.Decrement(ref _active); }
    }
}

internal readonly record struct ServiceCounts(int Calls, int FailedFirst, int BackoffSeen, int Cancelled, int Items, int Unexpected)
{
    internal ServiceCounts Since(ServiceCounts b) => new(Calls-b.Calls, FailedFirst-b.FailedFirst,
        BackoffSeen-b.BackoffSeen, Cancelled-b.Cancelled, Items-b.Items, Unexpected-b.Unexpected);
}

// Reuse the D03 counted direct/pooled source-backed next adapters. No allocating Task adapter
// is added to the client measured by this probe.
internal sealed class ClientInterceptor(bool source) : ISharpLinkClientInterceptor
{
    private int _entered, _pending, _resumed;
    internal (int Entered, int Pending, int Resumed, int Active) Capture() =>
        (Volatile.Read(ref _entered), Volatile.Read(ref _pending), Volatile.Read(ref _resumed), 0);

    public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(SharpLinkClientInvocationContext context,
        SharpLinkClientInvocationDelegate next)
    {
        Interlocked.Increment(ref _entered);
        var pending = next(context);
        return source ? AwaitNextAsync(pending) : pending;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<SharpLinkClientInvocationResult> AwaitNextAsync(ValueTask<SharpLinkClientInvocationResult> task)
    {
        if (!task.IsCompleted)
            Interlocked.Increment(ref _pending);
        var result = await task.ConfigureAwait(false);
        Interlocked.Increment(ref _resumed);
        return result;
    }
}

internal sealed class ServerInterceptor(bool callback) : ISharpLinkServerInterceptor
{
    private int _entered, _pending, _resumed, _active;
    internal (int Entered, int Pending, int Resumed, int Active) Capture() =>
        (Volatile.Read(ref _entered), Volatile.Read(ref _pending), Volatile.Read(ref _resumed), Volatile.Read(ref _active));

    public ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
    {
        Interlocked.Increment(ref _entered);
        return callback ? SuspendAsync(context, next) : next(context);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask SuspendAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
    {
        Interlocked.Increment(ref _active);
        try
        {
            Interlocked.Increment(ref _pending);
            await Task.Yield(); // IsCompleted is specified false; real continuation, no fake clock.
            Interlocked.Increment(ref _resumed);
            await next(context).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref _active); }
    }
}

internal sealed class RetryPolicy(TimeSpan delay) : ISharpLinkRetryPolicy
{
    private int _failed, _bad;
    internal (int Calls, int Bad) Capture() => (Volatile.Read(ref _failed), Volatile.Read(ref _bad));
    public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
    {
        Interlocked.Increment(ref _failed);
        if (context is { Attempt: 1, ErrorCode: SharpLinkErrorCode.Unavailable, ResponseObserved: true })
            return new(true, delay);
        Interlocked.Increment(ref _bad);
        return default;
    }
}

internal sealed class AdmissionPolicy : ISharpLinkEndpointAdmissionPolicy
{
    private int _acquired, _reported, _remoteFailed, _bad, _tokenMismatch;
    private readonly int[] _seen = new int[65_536];
    internal (int Acquired, int Reported, int RemoteFailed, int Bad) Capture() =>
        (Volatile.Read(ref _acquired), Volatile.Read(ref _reported), Volatile.Read(ref _remoteFailed),
            Volatile.Read(ref _bad) + Volatile.Read(ref _tokenMismatch));
    public SharpLinkEndpointAdmissionDecision TryAcquire(in SharpLinkEndpointCandidate endpoint, in RpcMethodDescriptor method)
    {
        var id = Interlocked.Increment(ref _acquired);
        if (Interlocked.CompareExchange(ref _seen[id & 65_535], id, 0) != 0)
            Interlocked.Increment(ref _tokenMismatch);
        return new(true, id, null);
    }
    public void Report(in SharpLinkEndpointOutcome outcome, long token)
    {
        if (token <= 0 || Interlocked.CompareExchange(ref _seen[(int)token & 65_535], 0, (int)token) != token)
            Interlocked.Increment(ref _tokenMismatch);
        Interlocked.Increment(ref _reported);
        if (outcome is { Kind: SharpLinkEndpointOutcomeKind.RemoteError, ErrorCode: SharpLinkErrorCode.Unavailable, ResponseObserved: true })
            Interlocked.Increment(ref _remoteFailed);
        else if (outcome is not { Kind: SharpLinkEndpointOutcomeKind.Success, ResponseObserved: true })
            Interlocked.Increment(ref _bad);
    }
}

internal sealed class TraceWitness : IDisposable
{
    private readonly ActivityListener? _listener;
    private readonly TracerProvider? _provider;
    private readonly CountingExporter? _exporter;
    private int _started, _stopped, _tagged;
    internal (int Started, int Stopped, int Exported, int Tagged) Capture() =>
        (Volatile.Read(ref _started), Volatile.Read(ref _stopped), _exporter?.Count ?? 0, Volatile.Read(ref _tagged));

    internal TraceWitness(Shape shape, bool server)
    {
        if (!(shape.IsActivity || shape.IsOtel)) return;
        var source = server ? SharpLinkTelemetry.ServerActivitySource : SharpLinkTelemetry.ClientActivitySource;
        if (shape.IsOtel)
        {
            _exporter = new();
            _provider = OpenTelemetry.Sdk.CreateTracerProviderBuilder().AddSource(source.Name)
                .SetSampler(new AlwaysOnSampler())
                .AddProcessor(new SimpleActivityExportProcessor(_exporter)).Build();
        }
        _listener = new ActivityListener
        {
            ShouldListenTo = s => ReferenceEquals(s, source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                shape.IsActivity ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) =>
                shape.IsActivity ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
            ActivityStarted = _ => Interlocked.Increment(ref _started),
            ActivityStopped = activity =>
            {
                Interlocked.Increment(ref _stopped);
                if (activity.Recorded && activity.GetTagItem("rpc.system") is "sharplink")
                    Interlocked.Increment(ref _tagged);
            }
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose()
    {
        _listener?.Dispose();
        _provider?.Dispose();
    }

    private sealed class CountingExporter : BaseExporter<Activity>
    {
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var activity in batch)
                if (activity.Recorded) Interlocked.Increment(ref _count);
            return ExportResult.Success;
        }
    }
}

internal static class BenchmarkEnvironment
{
    internal static async ValueTask<T> PrepareServiceAsync<T>(ISharpLinkClient client, CancellationToken token) where T : IService
    {
        var proxy = client.CreateProxy<T>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        return proxy.Service;
    }
}
