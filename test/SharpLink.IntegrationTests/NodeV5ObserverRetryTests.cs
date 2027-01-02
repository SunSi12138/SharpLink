using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

[RpcContract]
public interface IObservedRead : IService
{
    [Idempotent]
    ValueTask<int> Read(byte[] data, CancellationToken token);
    [Idempotent]
    ValueTask<byte[]> Load(CancellationToken token);
    ValueTask<int> Skip(IAsyncEnumerable<int> source, CancellationToken token);
    IAsyncEnumerable<int> TakeTwo(IAsyncEnumerable<int> source, CancellationToken token);
}

public sealed partial class NodeV5Tests
{
    private sealed class ObservedRead : IObservedRead
    {
        internal INodeV5Counter Callback = null!;
        internal int Executions;
        internal SharpLinkErrorCode? RemoteFailure;
        internal ushort RemoteDetail;
        internal readonly TaskCompletionSource ThirdStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<byte[]> Load(CancellationToken token)
        {
            Interlocked.Increment(ref Executions);
            if (RemoteFailure is { } code) throw new SharpLinkException(code, RemoteDetail, "Application result.");
            return ValueTask.FromResult(new byte[4096]);
        }

        public async ValueTask<int> Skip(IAsyncEnumerable<int> source, CancellationToken token)
        {
            await ThirdStarted.Task.WaitAsync(token);
            return 42;
        }

        public async IAsyncEnumerable<int> TakeTwo(IAsyncEnumerable<int> source, [EnumeratorCancellation] CancellationToken token)
        {
            await using var reader = source.GetAsyncEnumerator(token);
            for (int i = 0; i < 2; ++i)
            {
                if (!await reader.MoveNextAsync()) throw new InvalidOperationException("Missing input.");
                yield return reader.Current;
            }
            await ThirdStarted.Task.WaitAsync(token);
        }

        public ValueTask<int> Read(byte[] data, CancellationToken token)
        {
            Interlocked.Increment(ref Executions);
            return Callback.Add(data.Length, token);
        }
    }

    [Test]
    [NotInParallel]
    public async Task SuccessfulRemoteCallIsNotRetriedOnLocalResponseCapacityFailure()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder()
            .Configure(o => o.Compression.Providers.Add(new TestCompressionProvider())).Build();
        var pipe = "n5-ack-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe)
            .UseRuntimeContext(runtime).AllowAnonymous("in").Build();
        var handler = new ObservedRead();
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .UseRuntimeContext(runtime).UseLimits(new() { MaxIdempotentAttempts = 3, MaxExpandedBytes = 1024 }).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.OpenSessionAsync("out", ct);
        var proxy = session.GetProxy<IObservedRead>();
        using var samples = new FailureSamples();
        await ExpectAsync<SharpLinkException>(() => proxy.Load(ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
        CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.ResourceExhausted,
            "Decode", "framework", false, SharpLinkErrorDetails.ResourceExhausted.ServerDecodedBytes);
        Check(handler.Executions == 1 && server.CompressionSnapshot.CompressedResponses == 1 &&
            client.CompressionSnapshot is { CompressedBytes: 0, ExpandedBytes: 0, ActiveDecoders: 0 },
            "A local decode failure replayed an acknowledged call or leaked a decoder.");
        await session.SetResponseCompressionAsync(false, ct);
        Check((await proxy.Load(ct)).Length == 4096 && handler.Executions == 2, "A fresh call did not recover.");
        foreach (var code in new[] { SharpLinkErrorCode.Unavailable, SharpLinkErrorCode.ResourceExhausted })
        {
            var before = handler.Executions;
            handler.RemoteFailure = code;
            await ExpectAsync<SharpLinkException>(() => proxy.Load(ct).AsTask(), e => e.Code == code && e.DetailCode == 0);
            Check(handler.Executions == before + 1, "An application error was retried as an admission rejection.");
            CheckFailureEvent(samples.Calls.Last(), code, "RemoteReply", "remote", false);
        }
    }

    [Test]
    public async Task OnlyTheLocalAdmissionBoundaryCanAuthorizeRetryOfARejectedUnary()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-refusal-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverClock = new ManualTimeProvider();
        var clientClock = new ManualTimeProvider();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in")
            .ConfigureRuntime(b => b.UseTimeProvider(serverClock))
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        var handler = new ObservedRead();
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .ConfigureRuntime(b => b.UseTimeProvider(clientClock))
            .UseLimits(new() { MaxIdempotentAttempts = 3 }).Build();
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("out"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.OpenSessionAsync("out", ct);
        var proxy = session.GetProxy<IObservedRead>();
        handler.Callback = (await accepted.Task.WaitAsync(ct)).GetProxy<INodeV5Counter>();
        var policy = new NodeAdmissionPolicy(8, 8, 8, 8, MaxCallsPerSecond: 1);
        await client.UpdateAdmissionAsync(policy, cancellationToken: ct);
        Check(await proxy.Read([0], ct) == 2, "Callback did not consume the one available permit.");
        // Rejection by the callback's node must not cause the outer
        // invocation, which already entered business code, to run again.
        await ExpectAsync<SharpLinkException>(() => proxy.Read([0], ct).AsTask().WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted && e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        Check(handler.Executions == 2 && client.AdmissionRejections.Rate == 1, "Nested refusal replayed the caller.");
        handler.RemoteFailure = SharpLinkErrorCode.ResourceExhausted;
        handler.RemoteDetail = SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency;
        await ExpectAsync<SharpLinkException>(() => proxy.Load(ct).AsTask().WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted && e.DetailCode == 3);
        Check(handler.Executions == 3, "An application-provided detail authorized a retry.");

        // The receiving node's own rate window is already full. Keep it
        // fixed, and advance only the sender's two retry delays.
        await server.UpdateAdmissionAsync(policy, cancellationToken: ct);
        var refused = proxy.Load(ct).AsTask();
        foreach (var backoff in new[] { 10, 20 })
        {
            var delay = TimeSpan.FromMilliseconds(backoff);
            var due = clientClock.GetTimestamp() + delay.Ticks;
            while (!clientClock.HasActiveTimerAt(due) && !refused.IsCompleted) await Task.Delay(1, ct);
            Check(!refused.IsCompleted, "A local admission refusal lost its retry marker.");
            clientClock.Advance(delay);
        }
        await ExpectAsync<SharpLinkException>(() => refused.WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted && e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        Check(handler.Executions == 3 && server.AdmissionRejections.Rate == 3, "Wrong local admission attempt count.");
    }

    private sealed class BlockingUpload(TaskCompletionSource started, ManualResetEventSlim release, CancellationToken guard)
        : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Moves, Disposals;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            started.TrySetResult();
            // Deliberately block synchronously and ignore the RPC's cancellation.
            release.Wait(guard);
            return this;
        }

        public int Current => throw new InvalidOperationException("No input was requested.");
        public ValueTask<bool> MoveNextAsync()
        {
            Interlocked.Increment(ref Moves);
            return ValueTask.FromResult(false);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            return default;
        }
    }

    [Test]
    public async Task RemoteResultDoesNotWaitForSynchronousUploadEnumerationButRetirementDoes()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-skip-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in").Build();
        var handler = new ObservedRead();
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.OpenSessionAsync("out", ct);
        var proxy = session.GetProxy<IObservedRead>();
        using var release = new ManualResetEventSlim();
        var source = new BlockingUpload(handler.ThirdStarted, release, ct);
        Retirement retirement;
        try
        {
            var response = Task.Run(async () => await proxy.Skip(source, ct), ct);
            await handler.ThirdStarted.Task.WaitAsync(ct);
            Check(await response.WaitAsync(ct) == 42, "Synchronous enumeration blocked the remote result.");
            await source.Cancelled.Task.WaitAsync(ct);
            retirement = (await client.ReplaceInterceptorsAsync([], outbound: true, cancellationToken: ct)).Retirement;
            Check(!retirement.ReferencesReleased && retirement.RemainingStreams == 1 && source.Disposals == 0,
                "The blocked upload released its pipeline before returning.");
        }
        finally { release.Set(); }
        await retirement.WaitAsync(ct);
        Check(source.Moves == 0 && source.Disposals == 1 && session.IsActive,
            "A cancelled upload advanced, leaked its enumerator or disconnected the session.");
    }

    [Test]
    public async Task RemoteDuplexTerminalStopsAnUploadWithoutLosingTheOutputOrReplayingItsLateFailure()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-early-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in").Build();
        var handler = new ObservedRead();
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.OpenSessionAsync("out", ct);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<int> Upload([EnumeratorCancellation] CancellationToken token = default)
        {
            using var registration = token.Register(() =>
            {
                cancelled.TrySetResult();
                throw new InvalidOperationException("Rejected cancellation callback.");
            });
            yield return 41;
            yield return 42;
            handler.ThirdStarted.TrySetResult();
            try
            {
                await release.Task.WaitAsync(ct);
                throw new InvalidOperationException("Late producer failure.");
            }
            finally { exited.TrySetResult(); }
        }

        var stream = session.GetProxy<IObservedRead>().TakeTwo(Upload(), ct);
        await using var reader = stream.GetAsyncEnumerator(ct);
        try
        {
            Check(await reader.MoveNextAsync() && reader.Current == 41, "Missing first item.");
            Check(await reader.MoveNextAsync() && reader.Current == 42, "Missing second item.");
            await cancelled.Task.WaitAsync(ct);
            Check(!exited.Task.IsCompleted, "Producer returned before its release.");
        }
        finally { release.TrySetResult(); }
        await exited.Task.WaitAsync(ct);
        Check(!await reader.MoveNextAsync(), "An upload failure replaced the remote terminal.");
        Check(session.IsActive && session.ReservedStreamBytes == 0, "Duplex reservation remained active.");
    }

    private sealed class FailFirstEncode : ISharpLinkCompressionProvider
    {
        public string WireProfile => "test.retry/v1";
        internal int Attempts;

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Attempts) == 1)
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Unsent test attempt.");
            return false;
        }

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Expected a raw payload.");
    }

    [Test]
    [NotInParallel]
    public async Task UnsentRetryAndNestedCallbackHaveDistinctAttemptAndLogicalSpans()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var encoder = new FailFirstEncode();
        using var runtime = new SharpLinkRuntimeContextBuilder().Configure(o => o.Compression.Providers.Add(encoder)).Build();
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("in", IPAddress.Loopback, 0)
            .AllowAnonymous("in").UseRuntimeContext(runtime)
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        var handler = new ObservedRead();
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("in"), ct);
        await server.StartAsync(ct);
        var port = ((IPEndPoint)server.GetLocalEndPoint("in")!).Port;
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("out", "127.0.0.1", port)
            .AllowAnonymous("out").UseRuntimeContext(runtime).UseLimits(new() { MaxIdempotentAttempts = 2 }).Build();
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("out"), ct);
        await client.StartAsync(ct);
        var session = await client.OpenSessionAsync("out", ct);
        handler.Callback = (await accepted.Task.WaitAsync(ct)).GetProxy<INodeV5Counter>();
        var calls = new ConcurrentBag<string>();
        var durations = new ConcurrentBag<string>();
        static string Signature(string name, long count, IEnumerable<KeyValuePair<string, object?>> labels)
        {
            var fields = labels.ToDictionary(x => x.Key, x => x.Value);
            if (fields.Count != (name == "rpc.attempts" ? 5 : 4) || fields["rpc.kind"] is not "Unary")
                return $"Unexpected dimensions for {name}: {string.Join(", ", fields.Keys)}";
            return $"{name}/{count}/{fields["rpc.direction"]}/{fields["transport.role"]}/" +
                $"{fields["rpc.outcome"]}/{fields.GetValueOrDefault("rpc.stage")}";
        }
        using var meter = new MeterListener();
        meter.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name is "rpc.calls" or "rpc.attempts" or "rpc.duration")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
            calls.Add(Signature(instrument.Name, count, tags.ToArray())));
        meter.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
            durations.Add(double.IsFinite(seconds) && seconds >= 0 ? Signature("rpc.calls", 1, tags.ToArray()) : "invalid"));
        meter.Start();
        // Initialize before registration. The first ShouldListenTo callback can run
        // while the static source is still being constructed in an isolated test.
        var activitySource = NodeTelemetry.ActivitySource;
        var spans = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == activitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Add
        };
        ActivitySource.AddActivityListener(listener);
        var result = await session.GetProxy<IObservedRead>().Read(new byte[2048], ct);
        Check(result == 2049 && encoder.Attempts == 2 && handler.Executions == 1, "Wrong physical delivery count.");
        while (spans.Count < 7) await Task.Delay(10, ct);
        string[] expected =
        [
            "rpc.calls/1/outbound/dialer/ok/", "rpc.calls/1/inbound/listener/ok/",
            "rpc.calls/1/outbound/listener/ok/", "rpc.calls/1/inbound/dialer/ok/",
            "rpc.attempts/1/outbound/dialer/unavailable/unsent",
            "rpc.attempts/1/outbound/dialer/ok/submitted", "rpc.attempts/1/outbound/listener/ok/submitted"
        ];
        Check(calls.Order().SequenceEqual(expected.Order()), string.Join(", ", calls));
        Check(durations.Order().SequenceEqual(expected.Where(item => item.StartsWith("rpc.calls/", StringComparison.Ordinal)).Order()),
            $"Logical duration dimensions differ: {string.Join(", ", durations)}");
        var observed = spans.Select(a => Signature(a.OperationName + "s", 1, a.TagObjects)).Order().ToArray();
        Check(observed.SequenceEqual(calls.Order()), $"Meter and activity dimensions differ: {string.Join(", ", observed)}");
        Activity Call(string role, string direction) => spans.Single(a => a.OperationName == "rpc.call" &&
            Equals(a.GetTagItem("transport.role"), role) && Equals(a.GetTagItem("rpc.direction"), direction));
        var outer = Call("dialer", "outbound");
        var nested = Call("listener", "outbound");
        var attempts = spans.Where(a => a.OperationName == "rpc.attempt").ToArray();
        Check(spans.Count == 7 && attempts.Length == 3 && attempts.Count(a => a.ParentSpanId == outer.SpanId) == 2 &&
            attempts.Count(a => a.ParentSpanId == nested.SpanId) == 1 &&
            attempts.Count(a => Equals(a.GetTagItem("rpc.stage"), "submitted")) == 2 &&
            attempts.Single(a => Equals(a.GetTagItem("rpc.stage"), "unsent")).ParentSpanId == outer.SpanId &&
            nested.ParentSpanId == Call("listener", "inbound").SpanId, "Retry or callback activity parent mismatch.");
    }
}
