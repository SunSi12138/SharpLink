namespace SharpLink.IntegrationTests;

public sealed partial class GeneratedUnaryResultOwnerTests
{
    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public Task Temporary1228SampledOwnerHandoff(bool fullSample, bool explicitContext)
        => RunTemporary1228Handoff(fullSample, explicitContext, foreignAmbient: false);

    [Test]
    public Task Temporary1228DifferentAmbientFallsBack()
        => RunTemporary1228Handoff(fullSample: true, explicitContext: false, foreignAmbient: true);

    private static async Task RunTemporary1228Handoff(bool fullSample, bool explicitContext, bool foreignAmbient)
    {
        var impl = new GeneratedOwnerShutdownService();
        var transport = new RecordingListener();
        var builder = SharpLinkServerBuilder.Create().UseTransport(transport)
            .ReplaceService<IGeneratedOwnerShutdownService>(impl);
        await using var server = (SharpLinkServer)builder.Build();
        var port = ((IPEndPoint)transport.LocalEndPoint!).Port;
        await using var client = SharpClientBuilder.Create().DisableRequestTimeout()
            .UseTcp("127.0.0.1", port).Build();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<IGeneratedOwnerShutdownService>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();

        var serverSource = SharpLinkTelemetry.ServerActivitySource;
        var matchingStops = 0;
        var stopsWithCurrent = 0;
        var actualMask = 0;
        Activity? foreign = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, serverSource),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => fullSample ?
                ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.PropagationData,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => fullSample ?
                ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.PropagationData,
            ActivityStarted = activity =>
            {
                var prior = activity.IsAllDataRequested;
                if (!fullSample) activity.IsAllDataRequested = false;
                if (foreignAmbient) foreign = new Activity("probe-request-ambient-override").Start();
                Volatile.Write(ref actualMask, (prior ? 1 : 0) | (activity.IsAllDataRequested ? 2 : 0));
            },
            ActivityStopped = stopped =>
            {
                Interlocked.Increment(ref matchingStops);
                if (ReferenceEquals(foreignAmbient ? foreign : stopped, Activity.Current))
                    Interlocked.Increment(ref stopsWithCurrent);
                foreign?.Stop();
            },
        };
        ActivitySource.AddActivityListener(listener);

        var invocation = (explicitContext ? service.ContextAsync() : service.PlainAsync()).AsTask();
        var published = false;
        var handoff = false;
        try
        {
            await impl.Source.Registered.Task.WaitAsync(guard.Token);
            ServerCallCancellationState? state = null;
            Require(SpinWait.SpinUntil(() =>
                connection.CallCancellations.TryGetValue(connection.LastAcceptedRequestId, out state) &&
                ReadOwnerField(state, "_detachedServer") is not null, TimeSpan.FromSeconds(5)),
                "actual response owner is pending");
            var transferred = ReadOwnerField(state!, "_deferredMetrics")!;
            handoff = ReadOwnerField(transferred, "_activity") is Activity;
            Require(!invocation.IsCompleted && impl.Source.Consumptions == 0 &&
                Volatile.Read(ref matchingStops) == 0, "activity and actual method remain pending");
            var candidate = Environment.GetEnvironmentVariable("SHARPLINK_PROBE_EXACT_CANDIDATE") == "1";
            Require(handoff == (candidate && fullSample && !explicitContext && !foreignAmbient),
                $"candidate={candidate} requestedFull={fullSample} actualBefore={(actualMask & 1) != 0} actualAfter={(actualMask & 2) != 0} context={explicitContext} handoff={handoff}");
            impl.Source.Complete(42);
            published = true;
            Require(await invocation.WaitAsync(guard.Token) == 42, "real generated response unchanged");
            Require(Volatile.Read(ref matchingStops) == 1 && Volatile.Read(ref stopsWithCurrent) == 1 &&
                impl.Source.Consumptions == 1, "selected original or deliberately overridden Activity current at sole Stop before response");
            Console.WriteLine($"PROBE1228 candidate={candidate} full={fullSample} context={explicitContext} handoff={handoff} stops={matchingStops} actualBefore={(actualMask & 1) != 0} actualAfter={(actualMask & 2) != 0}");
        }
        finally
        {
            if (!published) impl.Source.Complete(42);
            try { await invocation.WaitAsync(guard.Token); }
            catch { }
        }
    }
}
