using System.Diagnostics.Metrics;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueuedCompressionFollowsTheRequestThroughAdmissionAndDecode(bool deferredAdmission)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var rejected = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spans = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == NodeTelemetry.ActivitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.Kind != ActivityKind.Server || activity.GetTagItem("rpc.outcome") is not "capacity") return;
                Interlocked.Increment(ref spans);
                rejected.TrySetResult(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var meter = new MeterListener
        {
            InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name is "rpc.calls" or "rpc.duration")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        static bool Capacity(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var dimensions = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
            return dimensions.GetValueOrDefault("rpc.direction") is "inbound" &&
                dimensions.GetValueOrDefault("rpc.outcome") is "capacity";
        }
        long calls = 0;
        int durations = 0;
        meter.SetMeasurementEventCallback<long>((_, count, tags, _) =>
        {
            if (Capacity(tags)) Interlocked.Add(ref calls, count);
        });
        meter.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            if (Capacity(tags) && double.IsFinite(seconds) && seconds >= 0) Interlocked.Increment(ref durations);
        });
        meter.Start();
        var pipe = "n5-compressed-queue-" + Guid.NewGuid().ToString("N");
        var decoder = new PausedItemDecoder(ct);
        var clock = new InboundClock();
        // RLE has an eight-byte header/trailer. The two little-endian lengths
        // (4100 and 4096) give five runs, then 4096 copies of 42 give seventeen.
        const int compressed = 8 + 2 * (5 + 17);
        var limits = new NodeLimits { MaxCalls = 1, MaxQueuedCalls = 2, MaxCompressedBytes = compressed };
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseLimits(limits).ConfigureRuntime(b =>
            {
                if (deferredAdmission) b.UseTimeProvider(clock);
                b.Configure(o => o.Compression.Providers.Add(decoder));
            }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider()))).Build();
        var occupied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var counter = new Counter(0)
        {
            Nested = async (length, token) =>
            {
                (length == 0 ? occupied : executing).TrySetResult();
                await (length == 0 ? release : finish).Task.WaitAsync(token);
                return length;
            }
        };
        var read = new ObservedRead { Callback = counter };
        await using var service = await server.CreateServiceAsync<IObservedRead>(read, Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var one = await client.OpenSessionAsync("dial", ct);
        await using var two = await client.OpenSessionAsync("dial", ct);
        var first = one.GetProxy<IObservedRead>();
        var second = two.GetProxy<IObservedRead>();
        var data = Enumerable.Repeat((byte)42, 4096).ToArray();
        if (deferredAdmission)
        {
            clock.OnTimer = () => throw new InvalidOperationException("Cannot arm inbound deadline.");
            await ExpectAsync<SharpLinkException>(() => first.Read(data, ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.RemoteError);
            Check(server.CompressionSnapshot == default && !decoder.Entered.Task.IsCompleted,
                "Deferred rejection leaked compressed bytes or invoked the decoder.");
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var owner = first.Read([], ct).AsTask();
        var queued = new NodeCompressionSnapshot(0, compressed, 0, 0, 0, 0);
        try
        {
            await occupied.Task.WaitAsync(ct);
            var waiting = second.Read(data, cancel.Token).AsTask();
            while (server.AdmissionSnapshot.Queued == 0) await Task.Delay(1, ct);
            Check(server.CompressionSnapshot == queued && !decoder.Entered.Task.IsCompleted,
                $"The queued request must hold only its compressed representation. Got {server.CompressionSnapshot}.");
            await ExpectAsync<SharpLinkException>(() => first.Read(data, ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
                    e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.ServerRetainedCompressedBytes);
            Check(server.CompressionSnapshot == queued && server.AdmissionSnapshot.Queued == 1 &&
                await two.SetResponseCompressionAsync(false, ct) == 1, "Rejection disturbed the queue or blocked control.");
            await cancel.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => waiting, e => e.CancellationToken == cancel.Token);
            while (server.AdmissionSnapshot.Queued != 0 || server.CompressionSnapshot != default) await Task.Delay(1, ct);
            Check(read.Executions == 1 && !decoder.Entered.Task.IsCompleted, "A withdrawn request reached decoding.");

            var replacement = first.Read(data, ct).AsTask();
            while (server.AdmissionSnapshot.Queued == 0) await Task.Delay(1, ct);
            Check(server.CompressionSnapshot == queued, "The returned compressed budget was not reusable.");
            release.TrySetResult();
            Check(await owner.WaitAsync(ct) == 0, "The uncompressed owner failed.");
            await decoder.Entered.Task.WaitAsync(ct);
            Check(server.CompressionSnapshot == new NodeCompressionSnapshot(1, compressed, 4104, 0, 0, 0),
                "The decoder must inherit the queued charge exactly once.");
            decoder.Release.TrySetResult();
            await executing.Task.WaitAsync(ct);
            Check(server.CompressionSnapshot == new NodeCompressionSnapshot(0, 0, 4104, 0, 0, 0),
                "Only expanded bytes should remain during service execution.");
            finish.TrySetResult();
            Check(await replacement.WaitAsync(ct) == data.Length && read.Executions == 2 &&
                server.CompressionSnapshot == default && one.IsActive && two.IsActive,
                "The queued request leaked its budget or ran more than once.");
            var span = await rejected.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var fields = span.Events.Single(e => e.Name == "rpc.failure").Tags.ToDictionary(t => t.Key, t => t.Value);
            Check(spans == 1 && calls == 1 && durations == 1,
                $"Expected one routed capacity refusal. Found {spans} spans, {calls} calls and {durations} durations.");
            Check(fields["stage"] is "Decode", "The routed refusal must report the Decode stage.");
            Check(fields["detail_code"] is int detail &&
                detail == (int)SharpLinkErrorDetails.ResourceExhausted.ServerRetainedCompressedBytes,
                "The refusal must identify the compressed input reservation.");
        }
        finally
        {
            release.TrySetResult();
            decoder.Release.TrySetResult();
            finish.TrySetResult();
        }
    }

    [Test, NotInParallel]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task RoutedRejectionEndsBeforeItsObserverAndDoesNotDelayDrain(bool deferred, bool sampled)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-rejection-" + Guid.NewGuid().ToString("N");
        var clock = new InboundClock();
        var read = new ObservedRead();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseLimits(new() { MaxCompressedBytes = deferred ? 1024 : 1 })
            .ConfigureRuntime(b =>
            {
                if (deferred) b.UseTimeProvider(clock);
                b.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider()));
            }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(new TestCompressionProvider()))).Build();
        await using var service = await server.CreateServiceAsync<IObservedRead>(read, Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("dial", ct);
        var proxy = peer.GetProxy<IObservedRead>();
        var data = Enumerable.Repeat((byte)42, 4096).ToArray();
        var ambient = new AsyncLocal<object?>();
        var arming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fail = new ManualResetEventSlim();
        clock.OnTimer = () =>
        {
            ambient.Value = new object();
            arming.TrySetResult();
            fail.Wait(ct);
            throw new InvalidOperationException("Cannot arm inbound deadline.");
        };

        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        void Pause()
        {
            blocked.TrySetResult();
            resume.Wait(ct);
        }
        var stopped = new TaskCompletionSource<Activity>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == NodeTelemetry.ActivitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = span => { if (span.Kind == ActivityKind.Server) Pause(); },
            ActivityStopped = span => { if (span.Kind == ActivityKind.Server) stopped.TrySetResult(span); }
        };
        if (sampled) ActivitySource.AddActivityListener(listener);
        var duration = new TaskCompletionSource<(double Seconds, bool Leaked)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name == "rpc.duration")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "rpc.direction" && tag.Value is "inbound")
                {
                    if (!sampled) Pause();
                    duration.TrySetResult((seconds, ambient.Value != null));
                }
        });
        meter.Start();

        var code = deferred ? SharpLinkErrorCode.RemoteError : SharpLinkErrorCode.ResourceExhausted;
        var lower = TimeSpan.Zero;
        TimeSpan upper;
        Task? drain = null;
        try
        {
            var start = Stopwatch.GetTimestamp();
            var call = ExpectAsync<SharpLinkException>(() => proxy.Read(data, ct).AsTask(), e => e.Code == code);
            if (deferred)
            {
                await arming.Task.WaitAsync(ct);
                var inside = Stopwatch.GetTimestamp();
                await Task.Delay(50, ct);
                lower = Stopwatch.GetElapsedTime(inside);
                fail.Set();
            }
            await call.WaitAsync(ct);
            upper = Stopwatch.GetElapsedTime(start);
            await blocked.Task.WaitAsync(ct);
            Check(await peer.SetResponseCompressionAsync(false, ct) == 1, "The observer blocked the reader.");
            drain = peer.InitiateGoAwayAsync(ct).AsTask();
            await drain.WaitAsync(TimeSpan.FromSeconds(5), ct);
            // Bound the real call by the caller's elapsed time. Even a slow
            // machine spends longer than that interval inside ActivityStarted.
            if (sampled) await Task.Delay(upper + TimeSpan.FromMilliseconds(5), ct);
        }
        finally
        {
            fail.Set();
            resume.Set();
            if (drain != null) await drain;
        }
        var result = await duration.Task.WaitAsync(ct);
        Check(result.Seconds >= lower.TotalSeconds && result.Seconds <= upper.TotalSeconds,
            $"Expected duration in [{lower}, {upper}], got {result.Seconds} seconds.");
        Check(!result.Leaked && read.Executions == 0 && server.CompressionSnapshot == default,
            "Rejection retained the clock context, executed the service or leaked input.");
        if (sampled)
            CheckFailureEvent(await stopped.Task.WaitAsync(ct), code, deferred ? "Admission" : "Decode",
                "framework", false, deferred ? 0 : SharpLinkErrorDetails.ResourceExhausted.ServerRetainedCompressedBytes);
    }
}
