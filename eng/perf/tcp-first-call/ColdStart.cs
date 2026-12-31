using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Server;

namespace SharpLink.LoadTest;

internal static class ColdStart
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task Main()
    {
#if BASELINE
        var builder = SharpLinkServerBuilder.Create()
            .ReplaceService<ILoadTestService>(new LoadTestService())
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync();
#else
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("server", IPAddress.Loopback, 0)
            .AllowAnonymous("server").Build();
        await using var service = await server.CreateServiceAsync<ILoadTestService>(
            new LoadTestService(), Expose.On("server"));
        await server.StartAsync();
        var port = ((IPEndPoint)server.GetLocalEndPoint("server")!).Port;
#endif
        Console.WriteLine(Environment.Version);

        var sequence = 0;
        while (Console.ReadLine() is { } mode)
        {
            var milliseconds = await MeasureAsync(mode, port, ++sequence);
            Console.WriteLine(milliseconds.ToString("R", CultureInfo.InvariantCulture));
        }
    }

    private static async Task<double> MeasureAsync(string mode, int port, int sequence)
    {
#if BASELINE
        if (mode != "prepare")
            throw new ArgumentException(mode);
        var builder = SharpClientBuilder.Create();
        await using var client = builder.UseTcp("127.0.0.1", port)
            .UseConnectionPool(options => { options.MinConnections = 1; options.MaxConnections = 1; })
            .UseRequestTimeout(Timeout)
            .Build();
        using var guard = new CancellationTokenSource(Timeout);
        var start = Stopwatch.GetTimestamp();
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ILoadTestService>();
        await proxy.PrepareAsync(Timeout, guard.Token);
#else
        if (mode is not ("declared" or "undeclared")) throw new ArgumentException(mode);
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("server", "127.0.0.1", port)
            .AllowAnonymous("server").Build();
        using var guard = new CancellationTokenSource(Timeout);
        await client.StartAsync(guard.Token);
        var start = Stopwatch.GetTimestamp();
        var peer = await client.ConnectAsync("server", guard.Token);
        var proxy = peer.CreateProxy<ILoadTestService>();
        if (mode == "declared") await proxy.PrepareAsync(Timeout, guard.Token);
#endif
        var sum = await proxy.Service.AddAsync(sequence, 17);
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (sum != sequence + 17)
            throw new InvalidOperationException($"Invalid AddAsync result {sum} for request {sequence}.");
        return elapsed.TotalMilliseconds;
    }
}
