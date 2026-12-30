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
        ((ISharpLinkTypedInterceptorRegistryProvider)harness.Server).TypedInterceptors.Add(SharpLinkInterceptorRegistration.Response<int>(response.OnResponse));
        var service = harness.Service;
        using var meter = new ResponseMeter();

        await meter.CheckFailureAsync(service.FailMappedAsync(), SharpLinkErrorCode.ResourceExhausted, 1);
        Ensure(response.Hits == 0, "synchronous handler failure must skip the response hook");
        await meter.CheckFailureAsync(service.DescribeNumberAsync(1), SharpLinkErrorCode.Unavailable, 2);
        Ensure(response.Hits == 1, "the response hook throws once on inline success");

        InterceptorTestService.ResetDelayedCall();
        var pending = service.DelayedAsync();
        try
        {
            await InterceptorTestService.DelayedCallStarted.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!pending.IsCompleted && meter.Active == 1 &&
                meter.Failures.Count == 2 && meter.Durations.Count == 2, "pending handler retains the active scope");
        }
        finally
        {
            InterceptorTestService.FailDelayedCall();
        }
        await meter.CheckFailureAsync(pending, SharpLinkErrorCode.Internal, 3);
        Ensure(response.Hits == 1, "pending failure must skip the response hook");

        Ensure(await service.DescribeNumberAsync(40).AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 42,
            "subsequent calls must still transform replies");
        Ensure(meter.Started == 4 && meter.Completed == 1 &&
            meter.Active == 0 && meter.Failures.Count == 3 && meter.Durations.Count == 4 &&
            meter.Durations.Last() == "Ok" && response.Hits == 2, "recovery closes only its own scope");
    }

    internal sealed class ResponseMeter : IDisposable
    {
        private readonly MeterListener _meter;
        private long _started;
        private long _completed;
        private long _active;
        internal long Started => Volatile.Read(ref _started);
        internal long Completed => Volatile.Read(ref _completed);
        internal long Active => Volatile.Read(ref _active);
        internal ConcurrentQueue<string?> Failures { get; } = new();
        internal ConcurrentQueue<string?> Durations { get; } = new();

        internal ResponseMeter()
        {
            _meter = new MeterListener
            {
                InstrumentPublished = static (instrument, listener) =>
                {
                    if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                        instrument.Name is "sharplink.calls.started" or "sharplink.calls.completed" or
                            "sharplink.calls.failed" or "sharplink.calls.active" or "sharplink.calls.duration")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            _meter.SetMeasurementEventCallback<long>((instrument, delta, tags, _) =>
            {
                if (Tag(tags, "rpc.side") != "server")
                    return;
                switch (instrument.Name)
                {
                    case "sharplink.calls.started": Interlocked.Add(ref _started, delta); break;
                    case "sharplink.calls.completed": Interlocked.Add(ref _completed, delta); break;
                    case "sharplink.calls.active": Interlocked.Add(ref _active, delta); break;
                    case "sharplink.calls.failed": Failures.Enqueue(Tag(tags, "rpc.sharplink.status")); break;
                }
            });
            _meter.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            {
                if (instrument.Name == "sharplink.calls.duration" && Tag(tags, "rpc.side") == "server")
                    Durations.Enqueue(Tag(tags, "rpc.sharplink.status"));
            });
            _meter.Start();
        }

        public void Dispose() => _meter.Dispose();

        internal async Task CheckFailureAsync(ValueTask<int> call, SharpLinkErrorCode code, int count)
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
            Ensure(Started == count && Completed == 0 &&
                Active == 0 && Failures.Count == count && Durations.Count == count &&
                Failures.Last() == code.ToString() && Durations.Last() == code.ToString(),
                $"{code} must close exactly one failed scope before the reply");
        }

        private static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
        {
            foreach (var tag in tags)
                if (tag.Key == key)
                    return tag.Value as string;
            return null;
        }
    }

    internal sealed class RejectFirstResponse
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
