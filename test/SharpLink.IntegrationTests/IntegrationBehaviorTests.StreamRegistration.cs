using System.Diagnostics.Metrics;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel]
    public async Task CancellationDuringOutputRouteRegistrationShouldRetireTheRoute(bool duplex)
    {
        await using var harness = await TestHarness.CreateAsync(poolConfigure: options =>
        {
            options.MinConnections = 1;
            options.MaxConnections = 1;
        });
        var service = await harness.PrepareServiceAsync<ICallShapeService>();
        var client = (SharpLinkClient)harness.Client;
        var connection = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
        var server = (SharpLinkServer)harness.Server;
        var peer = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var timeout = TimeSpan.FromSeconds(5);
        using var caller = new CancellationTokenSource();
        var increments = 0;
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
            // The first route belongs to the client. Its Request has not been sent,
            // so no server stream or input producer can win this cancellation.
            if (delta == 1 && Interlocked.Increment(ref increments) == 1)
                caller.Cancel();
        });
        listener.Start();

        var stream = duplex
            ? service.DuplexCancellableNoPayloadAsync(ToAsyncEnumerable(new[] { 1 }, default), caller.Token)
            : service.ServerStreamCancellablePayloadAsync(1, caller.Token);
        var failure = await CaptureExceptionAsync(CollectAsync(stream, default)).WaitAsync(timeout);
        Ensure(failure is OperationCanceledException canceled && canceled.CancellationToken == caller.Token,
            $"expected caller cancellation, got {failure}");
        Ensure(increments == 1 && connection.PendingCalls.Count == 0 && connection.ActiveCallCount == 0 &&
            connection.PendingCalls.ActiveInputProducerCount == 0 && ServerCallAdmissionDiagnostics.ActiveCallCount(server) == 0 &&
            peer.Session.StreamManager.ActiveStreamCount == 0, "unpublished call must release both endpoints");
        var routes = connection.Session.StreamManager.ActiveStreamCount;
        var deltaAfterCancel = Interlocked.Read(ref balance);

        var next = await CollectAsync(service.ServerStreamCancellablePayloadAsync(2), default).WaitAsync(timeout);
        Ensure(next is [10, 11] && ReferenceEquals(connection.Session, GetSingleCreditTestSession(client)) &&
            ReferenceEquals(peer, ServerRegistryTestAccessor.ActiveConnections(server).Values.Single()),
            "the next stream must succeed on the original connection");
        await WaitUntilAsync(() => connection.ActiveCallCount == 0 && ServerCallAdmissionDiagnostics.ActiveCallCount(server) == 0);
        Ensure(routes == 0 && deltaAfterCancel == 0 && connection.Session.StreamManager.ActiveStreamCount == 0 &&
            peer.Session.StreamManager.ActiveStreamCount == 0 && Interlocked.Read(ref balance) == 0,
            $"OUTPUT_ROUTE_REGISTRATION: after cancellation routes={routes}, metric={deltaAfterCancel}, " +
            $"after reuse routes={connection.Session.StreamManager.ActiveStreamCount}, metric={balance}");
    }
}
