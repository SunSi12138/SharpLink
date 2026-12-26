using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace SharpLink.IntegrationTests;

public partial class TelemetryIntegrationTests
{
    [Test]
    public async Task ResponseOnlyFailuresShouldCloseServerMetricsOnceBeforeTheReply()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var response = new RejectFirstResponse();
        harness.Server.TypedInterceptors.Add(SharpLinkInterceptorRegistration.Response(response));
        var service = harness.Service;
        var started = 0L;
        var completed = 0L;
        var active = 0L;
        var failures = new ConcurrentQueue<string?>();
        var durations = new ConcurrentQueue<string?>();
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name is "sharplink.calls.started" or "sharplink.calls.completed" or
                        "sharplink.calls.failed" or "sharplink.calls.active" or "sharplink.calls.duration")
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((instrument, delta, tags, _) =>
        {
            if (Tag(tags, "rpc.side") != "server")
                return;
            switch (instrument.Name)
            {
                case "sharplink.calls.started": Interlocked.Add(ref started, delta); break;
                case "sharplink.calls.completed": Interlocked.Add(ref completed, delta); break;
                case "sharplink.calls.active": Interlocked.Add(ref active, delta); break;
                case "sharplink.calls.failed": failures.Enqueue(Tag(tags, "rpc.sharplink.status")); break;
            }
        });
        meter.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (instrument.Name == "sharplink.calls.duration" && Tag(tags, "rpc.side") == "server")
                durations.Enqueue(Tag(tags, "rpc.sharplink.status"));
        });
        meter.Start();

        await CheckFailureAsync(service.FailMappedAsync(), SharpLinkErrorCode.ResourceExhausted, 1);
        Ensure(response.Hits == 0, "synchronous handler failure must skip the response hook");
        await CheckFailureAsync(service.DescribeNumberAsync(1), SharpLinkErrorCode.Unavailable, 2);
        Ensure(response.Hits == 1, "the response hook throws once on inline success");

        InterceptorTestService.ResetDelayedCall();
        var pending = service.DelayedAsync();
        try
        {
            await InterceptorTestService.DelayedCallStarted.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!pending.IsCompleted && Volatile.Read(ref active) == 1 &&
                failures.Count == 2 && durations.Count == 2, "pending handler retains the active scope");
        }
        finally
        {
            InterceptorTestService.FailDelayedCall();
        }
        await CheckFailureAsync(pending, SharpLinkErrorCode.Internal, 3);
        Ensure(response.Hits == 1, "pending failure must skip the response hook");

        Ensure(await service.DescribeNumberAsync(40).AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 42,
            "subsequent calls must still transform replies");
        Ensure(Volatile.Read(ref started) == 4 && Volatile.Read(ref completed) == 1 &&
            Volatile.Read(ref active) == 0 && failures.Count == 3 && durations.Count == 4 &&
            durations.Last() == "Ok" && response.Hits == 2, "recovery closes only its own scope");

        async Task CheckFailureAsync(ValueTask<int> call, SharpLinkErrorCode code, int count)
        {
            try
            {
                _ = await call.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                throw new InvalidOperationException($"expected {code}");
            }
            catch (SharpLinkException error)
            {
                Ensure(error.Code == code, $"unexpected response status {error.Code}");
            }
            Ensure(Volatile.Read(ref started) == count && Volatile.Read(ref completed) == 0 &&
                Volatile.Read(ref active) == 0 && failures.Count == count && durations.Count == count &&
                failures.Last() == code.ToString() && durations.Last() == code.ToString(),
                $"{code} must close exactly one failed scope before the reply");
        }

        static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
        {
            foreach (var tag in tags)
                if (tag.Key == key)
                    return tag.Value as string;
            return null;
        }
    }

    private sealed class RejectFirstResponse : ISharpLinkResponseInterceptor<int>
    {
        private int _hits;
        internal int Hits => Volatile.Read(ref _hits);

        public int OnResponse(int response, SharpLinkUnaryCallContext context)
        {
            if (Interlocked.Increment(ref _hits) == 1)
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "synchronous response rejection");
            return response + 1;
        }
    }
}
