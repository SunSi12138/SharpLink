namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task DynamicSingletonResponseFailureShouldHaveOneServerScope()
    {
        using var plugin = PluginBundle.Load("response-only-metrics");
        await using var harness = await DynamicHarness.CreateAsync();
        await RegisterAllAsync(harness, plugin);
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);
        var response = new TelemetryIntegrationTests.RejectFirstResponse();
        ((ISharpLinkTypedInterceptorRegistryProvider)harness.Server).TypedInterceptors.Add(SharpLinkInterceptorRegistration.Response<int>(response.OnResponse));

        var starts = 0;
        var stops = 0;
        var errors = 0;
        using var traces = new ActivityListener
        {
            ShouldListenTo = static source => ReferenceEquals(source, SharpLinkTelemetry.ServerActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                if (activity.OperationName == "sharplink.rpc")
                    Interlocked.Increment(ref starts);
            },
            ActivityStopped = activity =>
            {
                if (activity.OperationName != "sharplink.rpc")
                    return;
                if (activity.Status == ActivityStatusCode.Error)
                    Interlocked.Increment(ref errors);
                Interlocked.Increment(ref stops);
            }
        };
        ActivitySource.AddActivityListener(traces);
        using var meter = new TelemetryIntegrationTests.ResponseMeter();

        // A synchronous exception here belongs to the already started invocation,
        // even though it unwinds through the dynamic singleton acquisition path.
        await meter.CheckFailureAsync(Invoke(), SharpLinkErrorCode.Unavailable, 1);
        Ensure(response.Hits == 1 && Volatile.Read(ref starts) == 1 && Volatile.Read(ref stops) == 1 &&
            Volatile.Read(ref errors) == 1, "one failing response must produce one failed server activity");

        Ensure(await Invoke().AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 42 &&
            plugin.GetStaticInt("Created") == 1 && response.Hits == 2, "the same singleton can respond again");
        Ensure(meter.Started == 2 && meter.Active == 0 && meter.Completed == 1 && meter.Failures.Count == 1 &&
            meter.Durations.Count == 2 && meter.Durations.Last() == "Ok" && Volatile.Read(ref starts) == 2 &&
            Volatile.Read(ref stops) == 2 && Volatile.Read(ref errors) == 1, "recovery owns one successful scope");

        ValueTask<int> Invoke()
            => InvokeValueTaskAsync<int>(proxy, plugin.ContractType, "UnaryAsync", 40, CancellationToken.None);
    }
}
