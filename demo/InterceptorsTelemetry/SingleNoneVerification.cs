using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using DemoBase;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Runtime;

internal static class SingleNoneVerification
{
    internal static async Task RunAsync()
    {
        var clientSource = SharpLinkTelemetry.ClientActivitySource;
        var serverSource = SharpLinkTelemetry.ServerActivitySource;
        Require(!clientSource.HasListeners() && !serverSource.HasListeners(),
            "the single-None witness requires an uninstrumented process");

        var owner = typeof(IObservedService).Assembly;
        var manifest = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
            .Single(item => ReferenceEquals(item.OwnerAssembly, owner));
        var contract = manifest.Contracts.Single(item => item.ContractType == typeof(IObservedService));
        var method = contract.Methods.Single(item => item.Name == nameof(IObservedService.AddAsync));
        var sampled = new ConcurrentQueue<ActivitySource>();
        var started = 0;
        var stopped = 0;
        ActivitySamplingResult Sample(ActivitySource source, string name)
        {
            if (name == "sharplink.rpc")
                sampled.Enqueue(source);
            return ActivitySamplingResult.None;
        }

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, clientSource) || ReferenceEquals(source, serverSource),
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => Sample(options.Source, options.Name),
            SampleUsingParentId = (ref ActivityCreationOptions<string> options) => Sample(options.Source, options.Name),
            ActivityStarted = _ => Interlocked.Increment(ref started),
            ActivityStopped = _ => Interlocked.Increment(ref stopped)
        };
        ActivitySource.AddActivityListener(activityListener);

        var durations = new ConcurrentQueue<(string? Side, string? Status, double Value)>();
        var bothSides = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = static (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name == "sharplink.calls.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            string? side = null;
            string? status = null;
            object? contractTag = null;
            object? methodTag = null;
            foreach (var tag in tags)
            {
                switch (tag.Key)
                {
                    case "rpc.side": side = tag.Value as string; break;
                    case "rpc.sharplink.status": status = tag.Value as string; break;
                    case "rpc.sharplink.contract_id": contractTag = tag.Value; break;
                    case "rpc.sharplink.method_id": methodTag = tag.Value; break;
                }
            }

            if (contractTag is long contractId && contractId == contract.ContractId &&
                methodTag is long methodId && methodId == method.MethodId)
            {
                durations.Enqueue((side, status, value));
                if (durations.Any(item => item.Side == "client") && durations.Any(item => item.Side == "server"))
                    bothSides.TrySetResult();
            }
        });
        meterListener.Start();

        var port = DemoStream.GetFreePort();
        using var app = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = DemoTcp.CreateServer<IObservedService, ObservedService>(port);
        var serverTask = DemoTcp.StartServerAsync(server, app.Token);
        var client = DemoTcp.CreateClient(port);
        try
        {
            var proxy = client.CreateProxy<IObservedService>();
            await client.ConnectAsync(app.Token);
            await proxy.PrepareAsync(TimeSpan.FromSeconds(5), app.Token);
            Require(await proxy.Service.AddAsync(20, 22, app.Token) == 42, "generated Unary result");
            await bothSides.Task.WaitAsync(app.Token);

            Require(Volatile.Read(ref started) == 0 && Volatile.Read(ref stopped) == 0,
                "the sole None sampler must not create an Activity");
            Require(sampled.Any(source => ReferenceEquals(source, clientSource)) &&
                    sampled.Any(source => ReferenceEquals(source, serverSource)),
                "both SharpLink sources must consult the sampler");
            Require(durations.Count == 2 && durations.All(item => item.Status == "Ok" &&
                    double.IsFinite(item.Value) && item.Value >= 0),
                "each side must still record one successful duration");
            Console.WriteLine("Single None: both sources sampled, zero Activities, one Ok duration per side.");
        }
        finally
        {
            await DemoTcp.ShutdownAsync(app, serverTask, client, server);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
