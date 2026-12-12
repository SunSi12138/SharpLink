using System.Net;
using System.Net.Sockets;
using System.Runtime.Loader;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.ProtocolV2CrossVersion;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
#if !SHARPLINK_BASELINE
        if (args.Length == 2 && args[0] == "abi")
        {
            var loader = new AssemblyLoadContext("baseline", isCollectible: true);
            try
            {
                var assembly = loader.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
                await using var client = SharpClientBuilder.Create().DisableRequestTimeout()
                    .UseTcp(IPAddress.Loopback.ToString(), 1).Build();
                var registration = client.RegisterAssembly(assembly);
                Console.WriteLine($"ABI {registration.Error?.Code}: {registration.Error?.Message}");
                return !registration.Succeeded &&
                    registration.Error?.Code == SharpLinkAssemblyRegistrationErrorCode.IncompatibleManifest ? 0 : 3;
            }
            finally
            {
                loader.Unload();
            }
        }
#endif
        if (args.Length == 1 && args[0] is "server" or "reject-server")
            return await RunServerAsync(args[0] == "reject-server").ConfigureAwait(false);
        if (args.Length == 2 &&
            string.Equals(args[0], "client", StringComparison.Ordinal) &&
            int.TryParse(args[1], out var port))
        {
            return await RunClientAsync(port).ConfigureAwait(false);
        }

        Console.Error.WriteLine("Usage: <server | reject-server | client PORT | abi BASELINE_DLL>");
        return 2;
    }

    private static async Task<int> RunServerAsync(bool reject)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = SharpLinkServerBuilder.Create()
#if SHARPLINK_BASELINE
            .UseTcp(0, IPAddress.Loopback.ToString());
#else
            .UseTcp(0, IPAddress.Loopback);
#endif
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(timeout.Token).ConfigureAwait(false);
        Console.WriteLine($"SERVER_READY {port}");
        Console.Out.Flush();
        try
        {
            if (reject)
            {
                if (await Console.In.ReadLineAsync(timeout.Token).ConfigureAwait(false) != "STOP")
                    return 4;
            }
            else
            {
                await CrossVersionService.CompletionObserved.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            await server.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Console.WriteLine($"SERVER_CALLS {CrossVersionService.Calls}");
            if (CrossVersionService.Calls != (reject ? 0 : 5))
                return 5;
            Console.WriteLine("SERVER_PASS");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"SERVER_FAIL {exception}");
            return 1;
        }
    }

    private static async Task<int> RunClientAsync(int port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = SharpClientBuilder.Create()
            .DisableRequestTimeout()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .Build();
        try
        {
            try
            {
                await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unimplemented)
            {
                Console.WriteLine($"CONNECT_REJECT {error.Code}");
                return 12;
            }
            Console.WriteLine("CONNECT_OK");
#if SHARPLINK_BASELINE
            var service = client.Get<ICrossVersionService>();
#else
            var proxy = client.CreateProxy<ICrossVersionService>();
            await proxy.PrepareAsync(TimeSpan.FromSeconds(5), timeout.Token).ConfigureAwait(false);
            var service = proxy.Service;
#endif
            var result = await service.AddAsync(20, 22).ConfigureAwait(false);
            if (result != 42)
                throw new InvalidOperationException($"Unexpected current-package process result: {result}.");

            var upload = await service.SumAsync(ToAsyncEnumerable([3, 5, 7])).ConfigureAwait(false);
            if (upload != 15)
                throw new InvalidOperationException($"Unexpected current-package process upload sum: {upload}.");

            var download = await CollectAsync(service.RangeAsync(4)).ConfigureAwait(false);
            if (!download.SequenceEqual([0, 1, 2, 3]))
                throw new InvalidOperationException("Unexpected current-package process server stream.");

            var duplex = await CollectAsync(service.DoubleAsync(
                ToAsyncEnumerable([2, 4, 6]))).ConfigureAwait(false);
            if (!duplex.SequenceEqual([4, 8, 12]))
                throw new InvalidOperationException("Unexpected current-package process duplex stream.");

            await service.CompleteAsync().ConfigureAwait(false);
            Console.WriteLine("CLIENT_PASS");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"CLIENT_FAIL {exception}");
            return 1;
        }
    }

    private static async IAsyncEnumerable<int> ToAsyncEnumerable(IEnumerable<int> values)
    {
        foreach (var value in values)
        {
            yield return value;
            await Task.Yield();
        }
    }

    private static async Task<List<int>> CollectAsync(IAsyncEnumerable<int> values)
    {
        var result = new List<int>();
        await foreach (var value in values.ConfigureAwait(false))
            result.Add(value);
        return result;
    }
}

[RpcContract]
public interface ICrossVersionService : IService
{
    [NonCancellable]
    ValueTask<int> AddAsync(int left, int right);
    [NonCancellable]
    ValueTask<int> SumAsync(IAsyncEnumerable<int> values);
    [NonCancellable]
    IAsyncEnumerable<int> RangeAsync(int count);
    [NonCancellable]
    IAsyncEnumerable<int> DoubleAsync(IAsyncEnumerable<int> values);
    [Oneway]
    [NonCancellable]
    ValueTask CompleteAsync();
}

[RpcService]
public sealed class CrossVersionService : ICrossVersionService
{
    internal static TaskCompletionSource CompletionObserved { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static int Calls;

    public ValueTask<int> AddAsync(int left, int right)
    {
        Interlocked.Increment(ref Calls);
        return ValueTask.FromResult(left + right);
    }

    public async ValueTask<int> SumAsync(IAsyncEnumerable<int> values)
    {
        Interlocked.Increment(ref Calls);
        var sum = 0;
        await foreach (var value in values.ConfigureAwait(false))
            sum += value;
        return sum;
    }

    public async IAsyncEnumerable<int> RangeAsync(int count)
    {
        Interlocked.Increment(ref Calls);
        for (var value = 0; value < count; value++)
        {
            yield return value;
            await Task.Yield();
        }
    }

    public async IAsyncEnumerable<int> DoubleAsync(IAsyncEnumerable<int> values)
    {
        Interlocked.Increment(ref Calls);
        await foreach (var value in values.ConfigureAwait(false))
            yield return value * 2;
    }

    public ValueTask CompleteAsync()
    {
        Interlocked.Increment(ref Calls);
        CompletionObserved.TrySetResult();
        return ValueTask.CompletedTask;
    }
}
