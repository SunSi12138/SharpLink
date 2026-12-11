using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IStandalone1228 : IService
{
    [NonCancellable]
    ValueTask<int> AddAsync(int left, int right);
}

internal sealed class Standalone1228Service : IStandalone1228
{
    public async ValueTask<int> AddAsync(int left, int right)
    {
        await Task.Delay(1).ConfigureAwait(false);
        return left + right;
    }
}

internal static class Standalone1228
{
    internal static Task RunAsync(string[] args) => args switch
    {
        ["server", var sampling] => Server(sampling),
        ["client", var port] => Client(int.Parse(port)),
        _ => throw new ArgumentException("server full|propagation or client port"),
    };

    private static async Task Server(string sampling)
    {
        var full = sampling == "full";
        var count = 0;
        var invalid = 0;
        var source = SharpLinkTelemetry.ServerActivitySource;
        if (source.HasListeners()) throw new InvalidOperationException("extra server listener before standalone fixture");
        using var listener = new ActivityListener
        {
            ShouldListenTo = instrument => ReferenceEquals(instrument, source),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => full ?
                ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.PropagationData,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => full ?
                ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.PropagationData,
            ActivityStopped = stopped =>
            {
                if (stopped.IsAllDataRequested != full || !ReferenceEquals(Activity.Current, stopped))
                    Interlocked.Increment(ref invalid);
                Interlocked.Increment(ref count);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .ReplaceService<IStandalone1228>(new Standalone1228Service());
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync();
        Console.WriteLine($"PROBE_PORT {port}");
        if (Console.ReadLine() != "stop") throw new InvalidOperationException("missing stop");
        var hits = typeof(SharpLinkServer).GetField("Temporary1228StandaloneHits",
            BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null)
            ?? throw new InvalidOperationException("missing isolated probe field");
        Console.WriteLine("PROBE_RESULT " + JsonSerializer.Serialize(new
        {
            requested = sampling,
            actualMatching = Volatile.Read(ref count) - Volatile.Read(ref invalid),
            total = Volatile.Read(ref count), invalid = Volatile.Read(ref invalid),
            hits = (int)hits, preexistingListener = false,
        }));
        await server.StopAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task Client(int port)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseRequestTimeout(TimeSpan.FromSeconds(5)).Build();
        await client.ConnectAsync(guard.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<IStandalone1228>(client, guard.Token);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async slot =>
        {
            for (var i = 0; i < 128; i++)
                if (await service.AddAsync(slot, i).ConfigureAwait(false) != slot + i)
                    throw new InvalidOperationException("wrong generated response");
        }));
        Console.WriteLine("PROBE_CLIENT_SUCCESS 512");
        _ = Console.ReadLine();
        await client.StopAsync();
    }
}
