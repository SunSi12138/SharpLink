using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Client;

namespace SharpLink.Benchmarks;

// This standalone probe measures the real client observation wrappers with a reusable
// deterministic backend. It does not include transport, dispatcher or application payloads.
internal static class StreamTelemetryProbe
{
    private static readonly RpcMethodDescriptor Method = new(123, 456, RpcMethodKind.ServerStreaming,
        HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
    private static readonly RpcMetricIdentity Identity = new(Method);

    private delegate IAsyncEnumerable<int> LogicalObserver(SharpLinkClient client, RpcMethodDescriptor method,
        IAsyncEnumerable<int> stream, ClientCallLifetimeSource lifetimeSource, SharpLinkTelemetryDetailMode detail,
        RpcMetricIdentity? identity);

    private static readonly LogicalObserver? ObserveCombined = typeof(SharpLinkClient)
        .GetMethod("ObserveLogicalStream", BindingFlags.Instance | BindingFlags.NonPublic)?
        .MakeGenericMethod(typeof(int)).CreateDelegate<LogicalObserver>();

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CompleteLogicalInvocation")]
    private static extern IAsyncEnumerable<T> CompleteLogicalInvocation<T>(SharpLinkClient client, IAsyncEnumerable<T> stream);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ObserveStream")]
    private static extern IAsyncEnumerable<T> ObserveStream<T>(SharpLinkClient? declaringType, RpcMethodDescriptor method,
        IAsyncEnumerable<T> stream, ClientCallLifetimeSource lifetimeSource, SharpLinkTelemetryDetailMode detail,
        RpcMetricIdentity? identity);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLogicalInvocations")]
    private static extern ref int ActiveLogicalInvocations(SharpLinkClient client);

    internal static void Run(bool requireCandidate = true, int repetitions = 3, int streams = 4096)
    {
        Require(!SharpLinkTelemetry.ClientActivitySource.HasListeners() && !SharpLinkTelemetry.ServerActivitySource.HasListeners(),
            "standalone stream probe requires tracing off");
        Require(!requireCandidate || ObserveCombined is not null, "combined observation entry");
        var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1).DisableRequestTimeout().Build();
        try
        {
            using var backend = new Moves();
            var started = 0L;
            var completed = 0L;
            var failed = 0L;
            var abandoned = 0L;
            var active = 0L;
            var duration = 0L;
            var invalid = 0;
            using var listener = new MeterListener();
            listener.InstrumentPublished = static (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name is "sharplink.calls.started" or "sharplink.calls.completed" or
                        "sharplink.calls.failed" or "sharplink.calls.active" or "sharplink.calls.duration" or
                        "sharplink.calls.abandoned")
                    owner.EnableMeasurementEvents(instrument);
            };
            static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
            {
                foreach (var tag in tags)
                    if (tag.Key == name)
                        return tag.Value as string;
                return null;
            }
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                if (Tag(tags, "rpc.side") != "client")
                    return;
                switch (instrument.Name)
                {
                    case "sharplink.calls.started": Interlocked.Add(ref started, value); break;
                    case "sharplink.calls.completed": Interlocked.Add(ref completed, value); break;
                    case "sharplink.calls.failed":
                        if (Tag(tags, "rpc.sharplink.status") is not ("Cancelled" or "Internal"))
                            Interlocked.Increment(ref invalid);
                        Interlocked.Add(ref failed, value);
                        break;
                    case "sharplink.calls.active": Interlocked.Add(ref active, value); break;
                    case "sharplink.calls.abandoned":
                        if (Tag(tags, "rpc.sharplink.termination_reason") != "consumer_abandoned")
                            Interlocked.Increment(ref invalid);
                        Interlocked.Add(ref abandoned, value);
                        break;
                }
            });
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            {
                if (instrument.Name != "sharplink.calls.duration" || Tag(tags, "rpc.side") != "client")
                    return;
                if (value < 0 || Tag(tags, "rpc.sharplink.status") is not ("Ok" or "Cancelled" or "Internal"))
                    Interlocked.Increment(ref invalid);
                Interlocked.Increment(ref duration);
            });

            void Reset()
            {
                started = completed = failed = abandoned = active = duration = 0;
                invalid = 0;
            }

            // Measure the same server logical wrapper with and without Meter subscription.
            Measure("server-off", streams, repetitions, false, () => RunWindow(client, backend, streams, 4, true, false, false));
            listener.Start();

            foreach (var server in new[] { true, false })
            {
                foreach (var abandon in new[] { false, true })
                {
                    var count = streams;
                    var mode = (server ? "server" : "duplex") + (abandon ? "-abandon" : "-sync");
                    Measure(mode, count, repetitions, false,
                        () => RunWindow(client, backend, count, 4, server, true, abandon),
                        Reset, () => ValidCounts(count, abandon ? count : 0, abandon ? count : 0));
                }
            }

            // Real suspension: the backend publishes only after the observation wrapper
            // returns a pending ValueTask. Include allocation on all continuation threads.
            var pendingCount = Math.Max(128, streams / 4);
            Measure("server-pending", pendingCount, repetitions, true,
                () => RunWindow(client, backend, pendingCount, 4, true, true, false, pending: true),
                Reset, () => ValidCounts(pendingCount, 0, 0));

            Reset();
            VerifyFailureAndDisposal(client, backend);
            Require(ValidCounts(2, 2, 1), "fault and asynchronous disposal accounting");
            Require(Volatile.Read(ref invalid) == 0, "terminal status tags");
            Console.WriteLine("[StreamTelemetry] PASS exact terminal accounting and single consumption");

            bool ValidCounts(int count, int failedExpected, int abandonedExpected)
                => started == count && completed == count - failedExpected && failed == failedExpected &&
                    abandoned == abandonedExpected && active == 0 && duration == count && invalid == 0;
        }
        finally { client.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static IAsyncEnumerable<int> Wrap(SharpLinkClient client, Moves source, bool server, bool metrics)
    {
        if (server)
        {
            Interlocked.Increment(ref ActiveLogicalInvocations(client));
            if (!metrics)
                return CompleteLogicalInvocation(client, source);
            if (ObserveCombined is not null)
                return ObserveCombined(client, Method, source, ClientCallLifetimeSource.None,
                    SharpLinkTelemetryDetailMode.Detailed, Identity);
            return CompleteLogicalInvocation(client, ObserveStream<int>(null, Method, source,
                ClientCallLifetimeSource.None, SharpLinkTelemetryDetailMode.Detailed, Identity));
        }
        return ObserveStream<int>(null, Method, source, ClientCallLifetimeSource.None,
            SharpLinkTelemetryDetailMode.Detailed, Identity);
    }

    private static void RunWindow(SharpLinkClient client, Moves source, int count, int items,
        bool server, bool metrics, bool abandon, bool pending = false)
    {
        for (var i = 0; i < count; i++)
        {
            source.Reset(items, pending);
            var stream = Wrap(client, source, server, metrics);
            var enumerator = stream.GetAsyncEnumerator();
            var expected = abandon ? 1 : items + 1;
            for (var j = 0; j < expected; j++)
            {
                var move = enumerator.MoveNextAsync();
                if (pending)
                {
                    Require(!move.IsCompleted, "backend must suspend the observer");
                    source.PublishMove();
                }
                var hasNext = source.Wait(move);
                Require(hasNext == (j < items), "stream item or EOF");
                if (hasNext)
                    Require(enumerator.Current == 42, "original current value");
            }
            source.Wait(enumerator.DisposeAsync());
            Require(source.Consumed == expected && source.Disposed == 1, "one consumption per move and disposal");
            Require(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0, "logical count balanced");
        }
    }

    private static void VerifyFailureAndDisposal(SharpLinkClient client, Moves source)
    {
        source.Reset(1, pending: true, fault: true);
        var enumerator = Wrap(client, source, true, true).GetAsyncEnumerator();
        var move = enumerator.MoveNextAsync();
        source.PublishMove();
        try
        {
            _ = source.Wait(move);
            throw new Exception("missing source fault");
        }
        catch (InvalidOperationException e) when (ReferenceEquals(e, source.Failure)) { }
        Require(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0, "failed move releases logical count");
        source.Wait(enumerator.DisposeAsync());
        Require(source.Consumed == 1 && source.Disposed == 1, "fault consumed once");

        source.Reset(1, pending: false, pendingDispose: true);
        enumerator = Wrap(client, source, true, true).GetAsyncEnumerator();
        Require(source.Wait(enumerator.MoveNextAsync()), "first item");
        var dispose = enumerator.DisposeAsync();
        Require(!dispose.IsCompleted && ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 1,
            "logical owner retained until asynchronous disposal finishes");
        source.PublishDispose();
        source.Wait(dispose);
        Require(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 && source.Disposed == 1,
            "disposal releases the logical owner once");
    }

    private static void Measure(string mode, int count, int repetitions, bool processWide,
        Action run, Action? reset = null, Func<bool>? validate = null)
    {
        reset?.Invoke();
        run();
        Require(validate?.Invoke() ?? true, $"warm-up {mode}");
        for (var sample = 0; sample < repetitions; sample++)
        {
            reset?.Invoke();
            var before = processWide ? GC.GetTotalAllocatedBytes(true) : GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            run();
            var elapsed = Stopwatch.GetElapsedTime(start);
            var bytes = (processWide ? GC.GetTotalAllocatedBytes(true) : GC.GetAllocatedBytesForCurrentThread()) - before;
            Require(validate?.Invoke() ?? true, $"measurement count {mode}");
            Console.WriteLine(FormattableString.Invariant(
                $"[StreamTelemetry] mode={mode} sample={sample} streams={count} bytes={bytes} bytesPerStream={(double)bytes / count:F6} nsPerStream={elapsed.TotalNanoseconds / count:F3}"));
        }
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition)
            throw new InvalidOperationException($"Stream telemetry probe: {detail}");
    }

    private sealed class Moves : IAsyncEnumerable<int>, IAsyncEnumerator<int>, IValueTaskSource<bool>, IValueTaskSource, IDisposable
    {
        private ManualResetValueTaskSourceCore<bool> _move = new() { RunContinuationsAsynchronously = true };
        private ManualResetValueTaskSourceCore<bool> _dispose = new() { RunContinuationsAsynchronously = true };
        private readonly AutoResetEvent _ready = new(false);
        private readonly Action _signal;
        private int _items;
        private int _moves;
        private bool _pending;
        private bool _fault;
        private bool _pendingDispose;
        private bool _next;
        internal int Consumed { get; private set; }
        internal int Disposed { get; private set; }
        internal InvalidOperationException Failure { get; } = new("injected move fault");

        internal Moves() => _signal = () => _ready.Set();

        internal void Reset(int items, bool pending, bool fault = false, bool pendingDispose = false)
        {
            _items = items;
            _pending = pending;
            _fault = fault;
            _pendingDispose = pendingDispose;
            _moves = Consumed = Disposed = 0;
        }

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public int Current => 42;

        public ValueTask<bool> MoveNextAsync()
        {
            _move.Reset();
            _next = _moves++ < _items;
            if (!_pending)
                PublishMove();
            return new(this, _move.Version);
        }

        internal void PublishMove()
        {
            if (_fault)
                _move.SetException(Failure);
            else
                _move.SetResult(_next);
        }

        public ValueTask DisposeAsync()
        {
            Disposed++;
            if (!_pendingDispose)
                return ValueTask.CompletedTask;
            _dispose.Reset();
            return new(this, _dispose.Version);
        }

        internal void PublishDispose() => _dispose.SetResult(true);
        public void Dispose() => _ready.Dispose();

        internal bool Wait(ValueTask<bool> task)
        {
            var awaiter = task.ConfigureAwait(false).GetAwaiter();
            if (!awaiter.IsCompleted)
            {
                awaiter.UnsafeOnCompleted(_signal);
                Require(_ready.WaitOne(TimeSpan.FromSeconds(10)), "move wait timed out");
            }
            return awaiter.GetResult();
        }

        internal void Wait(ValueTask task)
        {
            var awaiter = task.ConfigureAwait(false).GetAwaiter();
            if (!awaiter.IsCompleted)
            {
                awaiter.UnsafeOnCompleted(_signal);
                Require(_ready.WaitOne(TimeSpan.FromSeconds(10)), "dispose wait timed out");
            }
            awaiter.GetResult();
        }

        bool IValueTaskSource<bool>.GetResult(short token)
        {
            Consumed++;
            return _move.GetResult(token);
        }
        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _move.GetStatus(token);
        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _move.OnCompleted(continuation, state, token, flags);
        void IValueTaskSource.GetResult(short token) => _dispose.GetResult(token);
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _dispose.GetStatus(token);
        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _dispose.OnCompleted(continuation, state, token, flags);
    }
}
