using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Model a timer thread that runs the first retry callback late. Keep
    // request, control and logical deadlines on the same monotonic clock.
    private sealed class LateBackoffClock(int delayMs) : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        internal readonly TaskCompletionSource BackoffArmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        internal void Advance(int ms) => _clock.Advance(TimeSpan.FromMilliseconds(ms));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromMilliseconds(10) || period != Timeout.InfiniteTimeSpan)
                return _clock.CreateTimer(callback, state, dueTime, period);
            var timer = _clock.CreateTimer(callback, state, TimeSpan.FromMilliseconds(delayMs), period);
            BackoffArmed.TrySetResult();
            return timer;
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(29)]
    [Arguments(30)]
    public async Task BindingAdmissionAndLateBackoffShareOneHundredMilliseconds(int backoffMs)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new LateBackoffClock(backoffMs);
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
        using var samples = new FailureSamples();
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

        var pending = proxy.Read([42], ct).AsTask();
        clock.Advance(40);
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        var first = await wire.ReadAsync(4, 0, 1);
        Check(first.Long() == route && first.Long() == TimeSpan.FromMilliseconds(60).Ticks,
            "Binding did not consume 40 ms of the wire budget.");
        var payload = first.Take(first.Remaining).ToArray();
        clock.Advance(30);
        // ResourceExhausted / AdmissionRate, no metadata, explicit admission marker.
        await wire.WriteAsync(5, 0, 1, [9, 0, 0, 0, 5, 0, 0, 0, 1]);
        await clock.BackoffArmed.Task.WaitAsync(ct);
        CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.ResourceExhausted,
            "Admission", "remote", false, SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        clock.Advance(backoffMs - 1);
        Check(!pending.IsCompleted && records.SequenceEqual(["rpc.attempts/1/capacity/submitted"]),
            "An attempt escaped the retry wait or completed the logical call early.");
        clock.Advance(1);

        if (backoffMs == 30)
        {
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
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
