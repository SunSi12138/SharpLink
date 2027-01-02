using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Model a timer thread that runs the first retry callback late. Keep
    // request, control and logical deadlines on the same monotonic clock.
    private class LateBackoffClock(int delayMs, int setupMs = 0) : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        internal Action? OnBackoff;
        internal readonly TaskCompletionSource BackoffArmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        internal void Advance(int ms) => _clock.Advance(TimeSpan.FromMilliseconds(ms));

        internal bool HasTimerAt(int ms) => _clock.HasActiveTimerAt(TimeSpan.FromMilliseconds(ms).Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromMilliseconds(10) || period != Timeout.InfiniteTimeSpan)
                return _clock.CreateTimer(callback, state, dueTime, period);
            if (setupMs != 0) Advance(setupMs);
            var timer = _clock.CreateTimer(callback, state, TimeSpan.FromMilliseconds(delayMs), period);
            OnBackoff?.Invoke();
            BackoffArmed.TrySetResult();
            return timer;
        }
    }

    private sealed class RetryCleanupClock() : LateBackoffClock(10)
    {
        internal bool ObserveAttempts;
        internal int Disposals;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            return ObserveAttempts && state is DeadlineCancellation ? new AttemptTimer(this, timer) : timer;
        }

        private sealed class AttemptTimer(RetryCleanupClock clock, ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public ValueTask DisposeAsync() => timer.DisposeAsync();
            public void Dispose()
            {
                timer.Dispose();
                if (Interlocked.Increment(ref clock.Disposals) != 1) return;
                // A failed cleanup left context flow suppressed before backoff.
                _ = ExecutionContext.SuppressFlow();
                throw new InvalidOperationException("Injected attempt timer disposal failure.");
            }
        }
    }

    [Test]
    [NotInParallel]
    public async Task RejectedAttemptTimerCannotDetachTheRetryFromItsLogicalActivity()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new RetryCleanupClock();
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new() { SendBytes = 1024, ControlReserve = 64, ResponseReserve = 64, MaxIdempotentAttempts = 2 })
            .ConfigureRuntime(builder => builder.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<IObservedRead>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IObservedRead)).Contract, 0x1000001);
        await preparing.WaitAsync(ct);

        // The body fits the negotiated payload but exceeds the local request lane.
        // Both attempts fail inside OpenCall, before a writer owns the request.
        // Read the complete W3C identifiers at the same point as an exporter.
        // Keep these values for a second check after both spans have stopped.
        var ids = new ConcurrentDictionary<Activity, (string? Parent, string? Id)>();
        using var samples = new FailureSamples(activity =>
        {
            // An earlier span exporter can read the binary parent before a
            // later listener needs the W3C string, including the trace flags.
            _ = activity.ParentSpanId;
            ids.TryAdd(activity, (activity.ParentId, activity.Id));
        });
        clock.ObserveAttempts = true;
        var pending = proxy.Service.Read(new byte[1024], ct).AsTask();
        await Task.WhenAny(pending, clock.BackoffArmed.Task).WaitAsync(ct);
        Check(clock.Disposals == 1 && clock.HasTimerAt(10),
            "The first attempt did not release its timer before backoff.");
        clock.Advance(10);
        await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
            error => error.Code == SharpLinkErrorCode.ResourceExhausted);
        var logical = samples.Calls.Single();
        var attempts = samples.Attempts;
        Check(attempts.Length == 2 && clock.Disposals == 3 && !clock.HasTimerAt(30000),
            "Expected exactly two attempt timer disposals and one backoff deadline disposal.");
        for (int i = 0; i < attempts.Length; ++i)
        {
            CheckFailureEvent(attempts[i], SharpLinkErrorCode.ResourceExhausted, "Queue", "framework", false,
                SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity, number: i + 1, submitted: false);
            var attempt = attempts[i];
            var stopped = ids[attempt];
            var parent = ids[logical];
            Check(stopped.Parent != null && stopped.Parent == parent.Id &&
                stopped.Id != null && stopped.Id == attempt.Id && parent.Id == logical.Id &&
                attempt.ParentId == logical.Id && ReferenceEquals(attempt.Parent, logical) &&
                attempt.TraceId == logical.TraceId && attempt.ParentSpanId == logical.SpanId,
                $"Attempt {i + 1} lost the logical call as its parent. " +
                $"At stop: {stopped.Parent} vs {parent.Id}, id {stopped.Id}. " +
                $"After stop: {attempt.ParentId} vs {logical.Id}, id {attempt.Id}. " +
                $"Same object: {ReferenceEquals(attempt.Parent, logical)}, " +
                $"trace: {attempt.TraceId == logical.TraceId}, span: {attempt.ParentSpanId == logical.SpanId}.");
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(29)]
    [Arguments(30)]
    public Task BindingAdmissionAndLateBackoffShareOneHundredMilliseconds(int backoffMs)
        => CheckBackoffDeadlineAsync(backoffMs, setupMs: 0);

    [Test, NotInParallel]
    public Task BackoffTimerRegistrationCannotExtendTheLogicalDeadline()
        => CheckBackoffDeadlineAsync(30, setupMs: 25);

    [Test, NotInParallel]
    [Arguments("attempt")]
    [Arguments("factory")]
    [Arguments("waiting")]
    public Task BackoffCancellationExposesOnlyTheOriginalCaller(string phase)
        => CheckBackoffDeadlineAsync(10, setupMs: 0, cancelAt: phase);

    private static async Task CheckBackoffDeadlineAsync(int backoffMs, int setupMs, string? cancelAt = null)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new LateBackoffClock(setupMs == 0 ? backoffMs : 10, setupMs);
        if (cancelAt == "factory") clock.OnBackoff = caller.Cancel;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new() { CallTimeout = TimeSpan.FromMilliseconds(100), MaxIdempotentAttempts = 2 })
            .ConfigureRuntime(builder => builder.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(IObservedRead)).Contract;
        var route = 0x1000001 + contract.Methods.TakeWhile(m => m.Name != nameof(IObservedRead.Read)).Count();
        var proxy = peer.GetProxy<IObservedRead>();
        using var samples = new FailureSamples(activity =>
        {
            if (cancelAt == "attempt" && activity.OperationName == "rpc.attempt") caller.Cancel();
        });
        var records = new ConcurrentQueue<string>();
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name is "rpc.calls" or "rpc.attempts")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var fields = tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value);
            records.Enqueue($"{instrument.Name}/{value}/{fields["rpc.outcome"]}/{fields.GetValueOrDefault("rpc.stage")}");
        });
        meter.Start();

        var pending = proxy.Read([42], caller.Token).AsTask();
        clock.Advance(40);
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        var first = await wire.ReadAsync(4, 0, 1);
        Check(first.Long() == route && first.Long() == TimeSpan.FromMilliseconds(60).Ticks,
            "Binding did not consume 40 ms of the wire budget.");
        var payload = first.Take(first.Remaining).ToArray();
        clock.Advance(30);
        // ResourceExhausted / AdmissionRate, no metadata, explicit admission marker.
        await wire.WriteAsync(5, 0, 1, [9, 0, 0, 0, 5, 0, 0, 0, 1]);
        if (cancelAt != "attempt") await clock.BackoffArmed.Task.WaitAsync(ct);
        if (cancelAt != null)
        {
            if (cancelAt == "waiting") caller.Cancel();
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                error => error.CancellationToken == caller.Token);
            CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.ResourceExhausted,
                "Admission", "remote", false, SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
            CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Cancelled, "Backoff", "caller", false);
            Check(!clock.HasTimerAt(80) && !clock.HasTimerAt(100), "Cancellation leaked a retry or deadline timer.");
            return;
        }
        CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.ResourceExhausted,
            "Admission", "remote", false, SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        // The delayed factory registers the retry tick at t=105. Stop at the
        // original t=100 cutoff and never let that later tick wake the caller.
        if (setupMs != 0) Check(clock.HasTimerAt(105), "The late retry timer did not register.");
        clock.Advance(backoffMs - setupMs - 1);
        Check(!pending.IsCompleted && records.SequenceEqual(["rpc.attempts/1/capacity/submitted"]),
            "An attempt escaped the retry wait or completed the logical call early.");
        clock.Advance(1);

        if (backoffMs == 30)
        {
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), ct),
                error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
            Check(!clock.HasTimerAt(105), "The retry kept its timer after expiry.");
            Check(records.SequenceEqual(["rpc.attempts/1/capacity/submitted", "rpc.calls/1/deadline/"]),
                "A retry was started at expiry or logical completion was recorded twice.");
            CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.DeadlineExceeded, "Backoff", "deadline", false);
            // Prove that request number two still belongs to a fresh call.
            pending = proxy.Read([42], ct).AsTask();
        }
        var second = await wire.ReadAsync(4, 0, 2);
        var remaining = TimeSpan.FromMilliseconds(backoffMs == 30 ? 100 : 1);
        Check(second.Long() == route && second.Long() == remaining.Ticks, "Unexpected replay or renewed retry budget.");
        second.End(payload);
        await wire.WriteAsync(5, 0, 2, [.. new byte[8], .. I32(42)]);
        Check(await pending.WaitAsync(ct) == 42, "The second request did not complete.");
        Check(!samples.Calls.Last().Events.Any(item => item.Name == "rpc.failure"),
            "A successful call inherited a failed attempt.");
        if (backoffMs == 29)
            Check(records.SequenceEqual(["rpc.attempts/1/capacity/submitted", "rpc.attempts/1/ok/submitted",
                "rpc.calls/1/ok/"]), "A successful retry was counted as a separate logical call.");
    }
}
