using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface ILocalModes : IService
{
    [Idempotent]
    ValueTask<int> RetryAsync(int slot, int value, CancellationToken cancellationToken = default);

    [NonCancellable, Timeout(30)]
    ValueTask<int> ExplicitAsync(int slot, int value);

    [NonCancellable]
    ValueTask<int> RegularAsync(int slot, int value);

    ValueTask<int> CooperativeAsync(int slot, int value, CancellationToken token = default);

    [Timeout(0.060)]
    ValueTask<int> ExpireAsync(int slot, CancellationToken token = default);

    ValueTask<int> CancelAsync(int slot, CancellationToken token = default);

    [NonCancellable]
    ValueTask<string> EchoAsync(string value);

    [NonCancellable]
    IAsyncEnumerable<int> DownloadAsync(int count);

    [NonCancellable]
    IAsyncEnumerable<string> DownloadPayloadAsync(int count);
}

internal sealed record Shape(string Name)
{
    internal const int C = 24;
    internal const string Immediate = "single-untimed-admit";
    internal bool ConfiguredImmediate => Name == Immediate;
    internal const string RepeatedBackoff = "retry-custom-repeated-backoff-named-admit";
    internal bool IsRetry => Name.StartsWith("retry-", StringComparison.Ordinal) || Name == "combo";
    internal bool IsBuiltIn => Name.Contains("builtin", StringComparison.Ordinal);
    internal bool IsCustom => Name.Contains("custom", StringComparison.Ordinal) || Name == "combo";
    internal bool HasAdmission => Name.EndsWith("-admit", StringComparison.Ordinal);
    internal bool NamedEndpoint => HasAdmission || Name.Contains("-named", StringComparison.Ordinal);
    internal bool FailFirst => Name.Contains("immediate", StringComparison.Ordinal) || Name.Contains("backoff", StringComparison.Ordinal);
    internal bool RepeatBackoff => Name == RepeatedBackoff;
    internal int FailuresPerCall => RepeatBackoff ? 2 : FailFirst ? 1 : 0;
    internal int MaxAttempts => Math.Max(2, FailuresPerCall + 1);
    internal bool FirstSuccess => Name == "retry-custom-first-noop-named-admit";
    internal int CallsPerWorkerPerBatch => FirstSuccess || ConfiguredImmediate ? 8 : 1;
    internal int CallsPerBatch => C * CallsPerWorkerPerBatch;
    internal bool Backoff => Name.Contains("backoff", StringComparison.Ordinal);
    internal TimeSpan Delay => Backoff || FirstSuccess ? TimeSpan.FromMilliseconds(5) : TimeSpan.Zero;
    internal bool IsExpiry => Name == "deadline-expire";
    internal bool IsCancel => Name == "caller-cancel";
    internal bool HasFailure => IsExpiry || IsCancel;
    internal bool Plain => Name.StartsWith("plain-", StringComparison.Ordinal) || Name is "meter-only" or "activity-all" or "otel-simple" or "otel-otlp-http";
    internal bool Explicit => Name == "deadline-explicit";
    internal bool Cooperative => Name is "deadline-cooperative" or "deadline-caller-token";
    internal bool WarmCallerToken => RepeatBackoff || Name == "deadline-caller-token";
    internal bool Timed => Name is not ("plain-untimed" or "client-next-untimed" or "deadline-off-match" or
        "retry-custom-untimed-backoff-named-admit" or Immediate);
    internal bool PendingHandler => Name is "plain-pending" or "client-next-pending" or "server-next-pending" or "client-source-pending";
    internal bool ClientInterception => Name.StartsWith("client-", StringComparison.Ordinal) || Name == "combo";
    internal bool ServerInterception => Name.StartsWith("server-", StringComparison.Ordinal) || Name == "combo";
    internal bool ClientSource => Name is "client-source-pending" or "combo";
    internal bool ServerCallback => Name is "server-callback-pending" or "combo";
    internal bool IsMeter => Name is "meter-only" or "combo";
    internal bool IsActivity => Name == "activity-all";
    internal bool IsOtel => Name == "otel-simple";
    internal bool IsOtlp => Name == "otel-otlp-http";
    internal bool IsPayload => Name.StartsWith("payload-string-", StringComparison.Ordinal);
    internal int PayloadChars => Name switch { "payload-string-64" => 64, "payload-string-1024" => 1024, _ => 0 };
    internal bool IsStream => Name.StartsWith("stream-", StringComparison.Ordinal);
    internal bool CreditProfile => Name is "stream-credit-wide" or "stream-credit-tight";
    internal bool CreditTight => Name == "stream-credit-tight";
    internal int ItemCount => Name switch { "stream-empty" => 0, "stream-one" => 1, "stream-eight" or "stream-credit-wide" or "stream-credit-tight" => 8, _ => 0 };
    internal int PerWorker => HasFailure || CreditProfile ? 64 : Backoff ? 256 : IsOtlp ? 1024 : IsStream || IsPayload ? 4096 : 8192;
    internal int WarmPerWorker => HasFailure || CreditProfile ? 16 : Backoff ? 64 : IsOtlp ? 512 : 4096;
    internal int LatencyPerWorker => HasFailure || CreditProfile ? 64 : Backoff ? 256 : IsOtlp ? 512 : 2048;
}

[RpcService]
public sealed class LocalModesService : ILocalModes
{
    private readonly Shape _shape;
    private readonly int[] _failedAttempts = new int[Shape.C];
    private readonly long[] _firstTime = new long[Shape.C];
    private int _calls, _failedFirst, _backoffSeen, _cancelled, _active, _items, _nonSuccess;
    public LocalModesService() : this(new("plain-timed")) { }
    internal LocalModesService(Shape shape) { _shape = shape; }
    internal ServiceCounts Capture() => new(Volatile.Read(ref _calls), Volatile.Read(ref _failedFirst),
        Volatile.Read(ref _backoffSeen), Volatile.Read(ref _cancelled), Volatile.Read(ref _items),
        Volatile.Read(ref _nonSuccess));
    internal int Active => Volatile.Read(ref _active);

    public ValueTask<int> RetryAsync(int slot, int value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _calls);
        var failures = _shape.FailuresPerCall;
        var attempt = _failedAttempts[slot];
        if (attempt > 0 && _shape.Backoff && Stopwatch.GetElapsedTime(_firstTime[slot]) >= _shape.Delay)
            Interlocked.Increment(ref _backoffSeen);
        if (attempt < failures)
        {
            _failedAttempts[slot] = attempt + 1;
            _firstTime[slot] = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _failedFirst);
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Local study: retriable server attempt");
        }
        _failedAttempts[slot] = 0;
        return new(slot + value);
    }

    public ValueTask<int> ExplicitAsync(int slot, int value)
    {
        Interlocked.Increment(ref _calls);
        return new(slot + value);
    }

    public ValueTask<int> RegularAsync(int slot, int value) => ExplicitAsync(slot, value);

    public ValueTask<int> CooperativeAsync(int slot, int value, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return RegularAsync(slot, value);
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

    internal static readonly string[] CreditPayload = [
        new('a', 256), new('b', 256), new('c', 256), new('d', 256),
        new('e', 256), new('f', 256), new('g', 256), new('h', 256)
    ];

    public async IAsyncEnumerable<string> DownloadPayloadAsync(int count)
    {
        Interlocked.Increment(ref _calls);
        Interlocked.Increment(ref _active);
        try
        {
            await Task.CompletedTask.ConfigureAwait(false);
            for (var i = 0; i < count; i++)
            {
                Interlocked.Increment(ref _items);
                yield return CreditPayload[i];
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

internal sealed class RetryPolicy(TimeSpan delay, int failuresPerCall) : ISharpLinkRetryPolicy
{
    private int _failed, _bad;
    internal (int Calls, int Bad) Capture() => (Volatile.Read(ref _failed), Volatile.Read(ref _bad));
    public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
    {
        Interlocked.Increment(ref _failed);
        if (context is { ErrorCode: SharpLinkErrorCode.Unavailable, ResponseObserved: true } &&
            context.Attempt >= 1 && context.Attempt <= failuresPerCall)
            return new(true, delay);
        Interlocked.Increment(ref _bad);
        return default;
    }
}

// Only correctness peers install the counting provider; timed arms use unwrapped TimeProvider.System.
internal sealed class BackoffClock(TimeSpan delay) : TimeProvider
{
    private int _armed, _fired;
    internal (int Armed, int Fired) Capture() => (Volatile.Read(ref _armed), Volatile.Read(ref _fired));
    public override long GetTimestamp() => System.GetTimestamp();
    public override long TimestampFrequency => System.TimestampFrequency;
    public override DateTimeOffset GetUtcNow() => System.GetUtcNow();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != delay || period != Timeout.InfiniteTimeSpan)
            return System.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref _armed);
        return System.CreateTimer(static state =>
        {
            var marker = (Marker)state!;
            Interlocked.Increment(ref marker.Owner._fired);
            marker.Callback(marker.State);
        }, new Marker(this, callback, state), dueTime, period);
    }

    private sealed record Marker(BackoffClock Owner, TimerCallback Callback, object? State);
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
    private readonly OtlpSink? _sink;
    private int _started, _stopped, _tagged;
    internal (int Started, int Stopped, int Exported, int Tagged) Capture() =>
        (Volatile.Read(ref _started), Volatile.Read(ref _stopped), _exporter?.Count ?? _sink?.Count ?? 0, Volatile.Read(ref _tagged));
    internal long WireBytes => _sink?.WireBytes ?? 0;

    internal TraceWitness(Shape shape, bool server)
    {
        if (!(shape.IsActivity || shape.IsOtel || shape.IsOtlp)) return;
        var source = server ? SharpLinkTelemetry.ServerActivitySource : SharpLinkTelemetry.ClientActivitySource;
        if (shape.IsOtel)
        {
            _exporter = new();
            _provider = OpenTelemetry.Sdk.CreateTracerProviderBuilder().AddSource(source.Name)
                .SetSampler(new AlwaysOnSampler())
                .AddProcessor(new SimpleActivityExportProcessor(_exporter)).Build();
        }
        if (shape.IsOtlp)
        {
            _sink = new();
            // Real OTLP exporter and serializer; no connection to a collector.
            var exporter = new OtlpTraceExporter(new OtlpExporterOptions {
                Endpoint = new Uri("http://127.0.0.1:1/v1/traces"),
                Protocol = OtlpExportProtocol.HttpProtobuf,
                HttpClientFactory = () => new HttpClient(_sink, disposeHandler: false),
            });
            _provider = OpenTelemetry.Sdk.CreateTracerProviderBuilder().AddSource(source.Name)
                .SetSampler(new AlwaysOnSampler())
                .AddProcessor(new SimpleActivityExportProcessor(exporter)).Build();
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

    private sealed class OtlpSink : HttpMessageHandler
    {
        private int _count;
        private long _wire;
        internal int Count => Volatile.Read(ref _count);
        internal long WireBytes => Volatile.Read(ref _wire);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath != "/v1/traces" || request.Method != HttpMethod.Post ||
                request.Content?.Headers.ContentType?.MediaType != "application/x-protobuf")
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            var payload = request.Content.ReadAsByteArrayAsync(cancellationToken).GetAwaiter().GetResult();
            if (payload.Length == 0)
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            Interlocked.Increment(ref _count);
            Interlocked.Add(ref _wire, payload.Length);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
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
