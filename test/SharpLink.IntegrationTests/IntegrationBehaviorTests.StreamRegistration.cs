using System.Diagnostics.Metrics;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel]
    public Task CancellationDuringOutputRouteRegistrationShouldRetireTheRoute(bool duplex)
        => CheckOutputRouteRegistrationAsync(duplex, clock: null);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel]
    public Task DeadlineDuringOutputRouteRegistrationShouldRetireTheRoute(bool duplex)
        => CheckOutputRouteRegistrationAsync(duplex, new ManualTimeProvider());

    private static async Task CheckOutputRouteRegistrationAsync(bool duplex, ManualTimeProvider? clock)
    {
        var budget = TimeSpan.FromMilliseconds(100);
        await using var harness = await TestHarness.CreateAsync(
            requestTimeout: clock is null ? null : budget,
            poolConfigure: options =>
            {
                options.MinConnections = 1;
                options.MaxConnections = 1;
            },
            clientTimeProvider: clock);
        var service = await harness.PrepareServiceAsync<ICallShapeService>();
        var client = (SharpLinkClient)harness.Client;
        var connection = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
        var server = (SharpLinkServer)harness.Server;
        var peer = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var timeout = TimeSpan.FromSeconds(5);
        using var caller = new CancellationTokenSource();
        var increments = 0;
        var completedDuringRegistration = false;
        long balance = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == SharpLinkTelemetry.Meter.Name &&
                instrument.Name == LifecycleMetricProbe.ActiveStreams)
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, delta, _, _) =>
        {
            Interlocked.Add(ref balance, delta);
            // The client counts its first route before publishing it. Check that the
            // pending call ended here, before the later send can detect expiry.
            if (delta != 1 || Interlocked.Increment(ref increments) != 1)
                return;
            var pendingBeforeAbort = connection.PendingCalls.Count;
            if (clock is null)
                caller.Cancel();
            else
                clock.Advance(budget);
            completedDuringRegistration = pendingBeforeAbort == 1 && connection.PendingCalls.Count == 0;
        });
        listener.Start();

        // Only the [Timeout] stream methods opt into the configured client budget.
        var stream = (duplex, clock) switch
        {
            (false, null) => service.ServerStreamCancellablePayloadAsync(1, caller.Token),
            (true, null) => service.DuplexCancellableNoPayloadAsync(ToAsyncEnumerable(new[] { 1 }, default), caller.Token),
            (false, _) => service.ServerStreamCancellableDefaultTimeoutPayloadAsync(1, caller.Token),
            (true, _) => service.DuplexCancellableDefaultTimeoutNoPayloadAsync(ToAsyncEnumerable(new[] { 1 }, default), caller.Token)
        };
        var failure = await CaptureExceptionAsync(CollectAsync(stream, default)).WaitAsync(timeout);
        Ensure(completedDuringRegistration, "pending call must finish before the output route is published");
        if (clock is null)
            Ensure(failure is OperationCanceledException canceled && canceled.CancellationToken == caller.Token,
                $"expected caller cancellation, got {failure}");
        else
            Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
                $"expected deadline expiry, got {failure}");
        Ensure(increments == 1 && connection.PendingCalls.Count == 0 && connection.ActiveCallCount == 0 &&
            connection.PendingCalls.ActiveInputProducerCount == 0 && ServerCallAdmissionDiagnostics.ActiveCallCount(server) == 0 &&
            peer.Session.StreamManager.ActiveStreamCount == 0, "unpublished call must release both endpoints");
        var routes = connection.Session.StreamManager.ActiveStreamCount;
        var deltaAfterAbort = Interlocked.Read(ref balance);

        var next = await CollectAsync(service.ServerStreamCancellablePayloadAsync(2), default).WaitAsync(timeout);
        Ensure(next is [10, 11] && ReferenceEquals(connection.Session, GetSingleCreditTestSession(client)) &&
            ReferenceEquals(peer, ServerRegistryTestAccessor.ActiveConnections(server).Values.Single()),
            "the next stream must succeed on the original connection");
        await WaitUntilAsync(() => connection.ActiveCallCount == 0 && ServerCallAdmissionDiagnostics.ActiveCallCount(server) == 0);
        Ensure(routes == 0 && deltaAfterAbort == 0 && connection.Session.StreamManager.ActiveStreamCount == 0 &&
            peer.Session.StreamManager.ActiveStreamCount == 0 && Interlocked.Read(ref balance) == 0,
            $"OUTPUT_ROUTE_REGISTRATION: after abort routes={routes}, metric={deltaAfterAbort}, " +
            $"after reuse routes={connection.Session.StreamManager.ActiveStreamCount}, metric={balance}");
    }
}
