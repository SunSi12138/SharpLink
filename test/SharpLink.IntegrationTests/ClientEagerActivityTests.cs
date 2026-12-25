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
               stopped[0].ParentId == parent.Id &&
               stopped[1].ParentId == parent.Id &&
               stopped[0].SpanId != stopped[1].SpanId,
            "both sibling streams must be direct children of parent with distinct SpanIds");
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

    private sealed class HoldClient : ISharpLinkClientInterceptor
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Activity? AtEntry;
        internal Activity? AtExit;

        public async ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            AtEntry = Activity.Current;
            try
            {
                await Release.Task.WaitAsync(context.CancellationToken).ConfigureAwait(false);
                return await next(context).ConfigureAwait(false);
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
                && activity.ParentId == parent.Id;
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
