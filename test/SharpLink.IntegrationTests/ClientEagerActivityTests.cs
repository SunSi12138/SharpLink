using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace SharpLink.IntegrationTests;

public sealed class ClientEagerActivityTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Test]
    public async Task PendingUnaryCallsRemainSiblingsOfTheSameCaller()
    {
        await using var harness = await InterceptorHarness.CreateAsync(requestTimeout: TimeSpan.FromSeconds(30));
        using var parent = new Activity("caller").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var telemetry = new ClientCompletions(parent);

        for (var i = 0; i < 2; i++)
        {
            InterceptorTestService.ResetDelayedCall();
            Activity? child = null;
            var publishedDetach = false;
            void ObserveChange(object? _, ActivityChangedEventArgs args)
            {
                if (ReferenceEquals(args.Previous, parent) && args.Current is { OperationName: "sharplink.rpc", Kind: ActivityKind.Client })
                    child = args.Current;
                else if (child is not null && ReferenceEquals(args.Previous, child))
                    publishedDetach = true;
            }
            ValueTask<int> pending;
            Activity.CurrentChanged += ObserveChange;
            try
            {
                pending = harness.Service.DelayedAsync();
            }
            finally
            {
                Activity.CurrentChanged -= ObserveChange;
            }
            try
            {
                Ensure(child is not null && !publishedDetach, "starting a pending call must not publish an extra Activity.Current change");
                Ensure(ReferenceEquals(Activity.Current, parent), "starting Unary must restore the caller before returning");
                await InterceptorTestService.DelayedCallStarted.WaitAsync(Bound);
                Ensure(!pending.IsCompleted && telemetry.Stops.Count == i, "a held remote result must keep its span open");
            }
            finally
            {
                InterceptorTestService.ReleaseDelayedCall();
            }
            Ensure(await pending.AsTask().WaitAsync(Bound) == 42, "the typed result must survive suspension");
            Ensure(ReferenceEquals(Activity.Current, parent), "awaiting Unary must resume in the caller's activity");
            telemetry.Verify(i + 1);
        }
        Ensure(telemetry.Stops.First().SpanId != telemetry.Stops.Last().SpanId, "sequential calls must have distinct spans");

        try
        {
            await harness.Service.FailMappedAsync().AsTask().WaitAsync(Bound);
            throw new InvalidOperationException("the service failure was lost");
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.ResourceExhausted)
        {
            Ensure(ReferenceEquals(Activity.Current, parent), "mapped service errors must return to the same caller");
        }
        telemetry.Verify(3, SharpLinkErrorCode.ResourceExhausted);
    }

    [Test]
    public async Task WorkInheritedBeforeParentStopsKeepsItsOriginalContext()
    {
        await using var harness = await InterceptorHarness.CreateAsync(requestTimeout: TimeSpan.FromSeconds(30));
        using var parent = new Activity("request-owner").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var telemetry = new ClientCompletions(parent);
        var startWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = RunInheritedWorkAsync();
        parent.Stop();
        startWork.SetResult();
        await work.WaitAsync(Bound);
        telemetry.Verify(1);

        async Task RunInheritedWorkAsync()
        {
            // This continuation was registered by the owning request before that request ended.
            await startWork.Task;
            Ensure(parent.IsStopped && ReferenceEquals(Activity.Current, parent), "work inherited the original request context");
            InterceptorTestService.ResetDelayedCall();
            var pending = harness.Service.DelayedAsync();
            try
            {
                Ensure(ReferenceEquals(Activity.Current, parent), "an eager RPC must restore even an already stopped inherited parent");
                await InterceptorTestService.DelayedCallStarted.WaitAsync(Bound);
                Ensure(!pending.IsCompleted, "the remote invocation must still own its result");
            }
            finally
            {
                InterceptorTestService.ReleaseDelayedCall();
            }
            Ensure(await pending.AsTask().WaitAsync(Bound) == 42 && ReferenceEquals(Activity.Current, parent),
                "the nested result must complete under the inherited caller without reactivating it");
        }
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task PendingOneWayAndClientStreamingKeepTheirOwnMiddlewareActivity(bool oneWay, bool cancel)
    {
        var hold = new HoldClient();
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: hold, requestTimeout: TimeSpan.FromSeconds(30));
        using var parent = new Activity("caller").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var telemetry = new ClientCompletions(parent);
        using var cts = new CancellationTokenSource();
        Task<int>? upload = null;
        Task pending = oneWay
            ? harness.Service.NotifyAsync(42).AsTask()
            : (upload = harness.Service.SumStreamAsync(Values(), cts.Token).AsTask());
        try
        {
            Ensure(!pending.IsCompleted && hold.AtEntry is { Kind: ActivityKind.Client } entry && entry.ParentId == parent.Id,
                "middleware must suspend inside its own client span");
            Ensure(ReferenceEquals(Activity.Current, parent), "handing off an eager call must restore its caller");
            Ensure(telemetry.Stops.IsEmpty, "detaching from the caller must not stop a pending span");
            if (cancel)
                cts.Cancel();
        }
        finally
        {
            hold.Release.TrySetResult();
        }
        try
        {
            await pending.WaitAsync(Bound);
            Ensure(!cancel && (upload is null || await upload == 42), "successful upload must return its typed result");
        }
        catch (OperationCanceledException) when (cancel && cts.IsCancellationRequested)
        {
        }
        Ensure(ReferenceEquals(Activity.Current, parent), "completion must resume the original caller");
        Ensure(ReferenceEquals(hold.AtEntry, hold.AtExit), "middleware must unwind under the same logical span");
        telemetry.Verify(1, cancel ? SharpLinkErrorCode.Cancelled : null);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingServerStreamingAndDuplexRemainSiblingsOfTheSameCaller(bool duplex)
    {
        var hold = new HoldClient();
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: hold, requestTimeout: TimeSpan.FromSeconds(30));
        using var parent = new Activity("caller").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var telemetry = new ClientCompletions(parent);

        using var cts = new CancellationTokenSource();
        var streamA = duplex
            ? harness.Service.FailDuplexAsync(Values(), cts.Token)
            : harness.Service.WaitStreamAsync(cts.Token);
        var streamB = duplex
            ? harness.Service.FailDuplexAsync(Values(), cts.Token)
            : harness.Service.WaitStreamAsync(cts.Token);

        await using var enumA = streamA.GetAsyncEnumerator(cts.Token);
        await using var enumB = streamB.GetAsyncEnumerator(cts.Token);

        Activity? childA = null;
        var publishedDetach = false;
        void ObserveChange(object? _, ActivityChangedEventArgs args)
        {
            if (ReferenceEquals(args.Previous, parent) && args.Current is { OperationName: "sharplink.rpc", Kind: ActivityKind.Client })
                childA = args.Current;
            else if (childA is not null && ReferenceEquals(args.Previous, childA))
                publishedDetach = true;
        }

        ValueTask<bool> moveA;
        Activity.CurrentChanged += ObserveChange;
        try
        {
            moveA = enumA.MoveNextAsync();
        }
        finally
        {
            Activity.CurrentChanged -= ObserveChange;
        }

        Ensure(childA is not null && !publishedDetach,
            "starting a pending stream MoveNextAsync must isolate ExecutionContext without publishing an extra detach");
        Ensure(ReferenceEquals(Activity.Current, parent),
            "starting first pending MoveNextAsync must preserve caller Activity.Current");
        Ensure(!moveA.IsCompleted, "held stream must remain pending");

        var moveB = enumB.MoveNextAsync();
        Ensure(ReferenceEquals(Activity.Current, parent),
            "starting a second sibling stream must preserve caller Activity.Current");
        Ensure(!moveB.IsCompleted, "second held stream must remain pending");

        cts.Cancel();
        hold.Release.TrySetResult();

        await ExpectCancellationOrErrorAsync(moveA);
        await ExpectCancellationOrErrorAsync(moveB);
        await enumA.DisposeAsync();
        await enumB.DisposeAsync();

        Ensure(ReferenceEquals(Activity.Current, parent),
            "disposing streams must keep caller Activity.Current intact");
        var stopped = telemetry.Stops.ToArray();
        Ensure(stopped.Length == 2 &&
               stopped[0].TraceId == parent.TraceId &&
               stopped[0].ParentSpanId == parent.SpanId &&
               stopped[1].TraceId == parent.TraceId &&
               stopped[1].ParentSpanId == parent.SpanId &&
               stopped[0].SpanId != stopped[1].SpanId,
            "both sibling streams must be direct children of parent with distinct SpanIds");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StaticStreamDisposalAndSynchronousEofUnderUnrelatedActivityMustPreserveQ(bool duplex)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var serverBuilder = SharpLinkServerBuilder.Create();
        serverBuilder.UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        await using var server = serverBuilder.Build();
        await using var client = SharpLinkClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .DisableRequestTimeout()
            .Build();
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var proxy = client.CreateProxy<ICompressionService>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);

        using var parentP = new Activity("caller-P").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var telemetry = new ClientCompletions(parentP);

        // Case 1: Start stream and read first item under P, then enter unrelated Activity Q and Dispose early.
        IAsyncEnumerable<byte[]> NewTwoItemCall() => duplex
            ? proxy.Service.DuplexBytesAsync(TwoInputs())
            : proxy.Service.DownloadBytesAsync(2, 1);

        var earlyStream = NewTwoItemCall();
        var earlyEnum = earlyStream.GetAsyncEnumerator(ct);
        Ensure(await earlyEnum.MoveNextAsync().AsTask().WaitAsync(ct), "first item under P");
        Ensure(ReferenceEquals(Activity.Current, parentP), "caller must remain in P after first MoveNext");

        using (var unrelatedQ = new Activity("unrelated-Q").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            var disposeTask = earlyEnum.DisposeAsync();
            Ensure(ReferenceEquals(Activity.Current, unrelatedQ),
                "synchronous DisposeAsync stop must not overwrite unrelated Activity Q with P");
            await disposeTask.AsTask().WaitAsync(ct);
            Ensure(ReferenceEquals(Activity.Current, unrelatedQ),
                "awaiting DisposeAsync must preserve unrelated Activity Q");
        }
        Ensure(ReferenceEquals(Activity.Current, parentP), "exiting Q must return to P");
        Ensure(telemetry.Stops.Count == 1, "early disposal must stop the RPC Activity exactly once");

        // Case 2 (N-06): Deterministic synchronous EOF under unrelated Activity Q (no wall-clock delay).
        // Short-circuiting with a 1-item synchronous IAsyncEnumerable through the real generated proxy
        // guarantees ObservedStream.MoveNextAsync() hits the synchronous EOF stop path under Q.
        await using var syncHarness = await InterceptorHarness.CreateAsync(
            clientInterceptor: new SyncSingleItemStreamClient(),
            requestTimeout: TimeSpan.FromSeconds(30));
        var eofStream = duplex
            ? syncHarness.Service.FailDuplexAsync(Values(), ct)
            : syncHarness.Service.WaitStreamAsync(ct);
        await using (var eofEnum = eofStream.GetAsyncEnumerator(ct))
        {
            var firstMove = eofEnum.MoveNextAsync();
            Ensure(firstMove.IsCompletedSuccessfully && firstMove.Result && eofEnum.Current == 7,
                "first synchronous item must complete under P");
            Ensure(ReferenceEquals(Activity.Current, parentP), "caller must remain in P after item 1");

            using (var unrelatedQ = new Activity("unrelated-Q-eof").SetIdFormat(ActivityIdFormat.W3C).Start())
            {
                var eofMove = eofEnum.MoveNextAsync();
                Ensure(eofMove.IsCompletedSuccessfully && !eofMove.Result,
                    "second MoveNextAsync must deterministically hit the synchronous EOF path");
                Ensure(ReferenceEquals(Activity.Current, unrelatedQ),
                    "synchronous EOF MoveNextAsync must not overwrite unrelated Activity Q with P");
                Ensure(!await eofMove.AsTask().WaitAsync(ct), "awaited synchronous EOF must return false");
                Ensure(ReferenceEquals(Activity.Current, unrelatedQ),
                    "awaiting EOF MoveNextAsync must preserve unrelated Activity Q");
            }
        }
        Ensure(ReferenceEquals(Activity.Current, parentP), "exiting Q after EOF must return to P");
        Ensure(telemetry.Stops.Count == 2, "normal synchronous EOF must stop the second RPC Activity exactly once");

        static async IAsyncEnumerable<byte[]> TwoInputs(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken inputCt = default)
        {
            yield return [1];
            await Task.Delay(TimeSpan.FromSeconds(5), inputCt);
            yield return [2];
        }
    }

    private sealed class SyncSingleItemStreamClient : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => ValueTask.FromResult((TResponse)(object)new SyncSingleItemStream());
    }

    private sealed class SyncSingleItemStream : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private int _state;
        public int Current => 7;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync()
        {
            if (_state == 0)
            {
                _state = 1;
                return ValueTask.FromResult(true);
            }
            _state = 2;
            return ValueTask.FromResult(false);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StaticStreamDynamicListenerAttachedDuringProgressCheckMustNotLeakActivity(bool duplex)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var clock = new PausingTimestampTimeProvider();
        var serverBuilder = SharpLinkServerBuilder.Create();
        serverBuilder.UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        await using var server = serverBuilder.Build();
        await using var client = SharpLinkClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseTimeProvider(clock)
            .DisableRequestTimeout()
            .Build();
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var proxy = client.CreateProxy<ICallShapeService>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);

        using var parent = new Activity("dynamic-listener-parent").SetIdFormat(ActivityIdFormat.W3C).Start();
        ClientCompletions? telemetry = null;
        try
        {
            // No ActivityListener attached when MoveNextAsync() begins!
            var stream = duplex
                ? proxy.Service.DuplexTimeoutNoPayloadAsync(SingleInput())
                : proxy.Service.ServerStreamTimeoutNoPayloadAsync();
            await using var reader = stream.GetAsyncEnumerator(ct);

            clock.ArmPauseOnNextTimestamp(() =>
            {
                // Dynamically attach the listener inside EnsureLogicalCallProgress's GetTimestamp call.
                telemetry = new ClientCompletions(parent);
            });

            var firstMove = reader.MoveNextAsync();
            Ensure(ReferenceEquals(Activity.Current, parent),
                "dynamically attached ActivityListener during MoveNextAsync startup must not leak child Activity into caller");
            while (await firstMove.AsTask().WaitAsync(ct))
                firstMove = reader.MoveNextAsync();
            Ensure(ReferenceEquals(Activity.Current, parent),
                "caller Activity.Current must remain parent after stream completion");
            Ensure(telemetry is not null && telemetry.Stops.Count == 1 &&
                   telemetry.Stops.First().TraceId == parent.TraceId &&
                   telemetry.Stops.First().ParentSpanId == parent.SpanId,
                "dynamically observed stream must produce one child span parented to caller");
        }
        finally
        {
            telemetry?.Dispose();
        }

        static async IAsyncEnumerable<int> SingleInput()
        {
            yield return 7;
            await Task.CompletedTask;
        }
    }

    private sealed class PausingTimestampTimeProvider : TimeProvider
    {
        private Action? _onNextTimestamp;

        internal void ArmPauseOnNextTimestamp(Action callback)
            => Interlocked.Exchange(ref _onNextTimestamp, callback);

        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref _onNextTimestamp, null)?.Invoke();
            return base.GetTimestamp();
        }
    }

    private static async Task ExpectCancellationOrErrorAsync(ValueTask<bool> move)
    {
        try
        {
            _ = await move.AsTask().WaitAsync(Bound);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SharpLinkException)
        {
        }
    }

    private sealed class HoldClient : ISharpLinkInterceptor
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Activity? AtEntry;
        internal Activity? AtExit;

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            AtEntry = Activity.Current;
            try
            {
                await Release.Task.WaitAsync(context.CancellationToken).ConfigureAwait(false);
                return await next.InvokeAsync(request).ConfigureAwait(false);
            }
            finally
            {
                AtExit = Activity.Current;
            }
        }
    }

    private static async IAsyncEnumerable<int> Values()
    {
        yield return 40;
        await Task.Yield();
        yield return 2;
    }

    private sealed class ClientCompletions : IDisposable
    {
        private readonly ActivityListener _activities;
        private readonly MeterListener _meter = new();
        private readonly ConcurrentQueue<string> _measurements = new();
        internal readonly ConcurrentQueue<Activity> Stops = new();

        internal ClientCompletions(Activity parent)
        {
            bool IsOurCall(Activity? activity) => activity is { OperationName: "sharplink.rpc", Kind: ActivityKind.Client }
                && activity.TraceId == parent.TraceId
                && activity.ParentSpanId == parent.SpanId;
            _activities = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == "SharpLink.Client",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (IsOurCall(activity))
                        Stops.Enqueue(activity);
                }
            };
            ActivitySource.AddActivityListener(_activities);
            _meter.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name is "sharplink.calls.completed" or "sharplink.calls.failed")
                    listener.EnableMeasurementEvents(instrument);
            };
            _meter.SetMeasurementEventCallback<long>((instrument, _, _, _) =>
            {
                if (IsOurCall(Activity.Current))
                    _measurements.Enqueue(instrument.Name);
            });
            _meter.Start();
        }

        internal void Verify(int count, SharpLinkErrorCode? error = null)
        {
            var stopped = Stops.ToArray();
            Ensure(stopped.Length == count && stopped[^1].Status == (error is null ? ActivityStatusCode.Ok : ActivityStatusCode.Error)
                && stopped[^1].StatusDescription == error?.ToString(), "the caller's child must stop once with its real status");
            var measurements = _measurements.ToArray();
            Ensure(measurements.Length == count && measurements[^1] == (error is null ? "sharplink.calls.completed" : "sharplink.calls.failed"),
                "one terminal measurement must be emitted under the logical client span");
        }

        public void Dispose()
        {
            _meter.Dispose();
            _activities.Dispose();
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
