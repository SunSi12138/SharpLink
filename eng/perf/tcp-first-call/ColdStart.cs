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
        var builder = SharpLinkServerBuilder.Create()
            .ReplaceService<ILoadTestService>(new LoadTestService())
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync();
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
#else
        var builder = SharpLinkClientBuilder.Create().DisableImplicitContractBinding();
        if (mode == "declared")
            builder.RequireContract<ILoadTestService>();
        else if (mode != "undeclared")
            throw new ArgumentException(mode);
#endif
        await using var client = builder.UseTcp("127.0.0.1", port)
            .UseConnectionPool(options => { options.MinConnections = 1; options.MaxConnections = 1; })
            .UseRequestTimeout(Timeout)
            .Build();
        using var guard = new CancellationTokenSource(Timeout);
        var start = Stopwatch.GetTimestamp();
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ILoadTestService>();
#if BASELINE
        await proxy.PrepareAsync(Timeout, guard.Token);
#endif
        var sum = await proxy.Service.AddAsync(sequence, 17);
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (sum != sequence + 17)
            throw new InvalidOperationException($"Invalid AddAsync result {sum} for request {sequence}.");
        return elapsed.TotalMilliseconds;
    }
}
