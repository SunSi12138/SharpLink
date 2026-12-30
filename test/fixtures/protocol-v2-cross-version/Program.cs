using System.Net;
using System.Net.Sockets;
#if SHARPLINK_2 || SHARPLINK_3
using Microsoft.Extensions.Logging;
using ClientBuilder = SharpLink.Client.SharpClientBuilder;
#else
using ClientBuilder = SharpLink.Client.SharpLinkClientBuilder;
#endif
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.ProtocolV2CrossVersion;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] is "server" or "reject-server")
            return await RunServerAsync(args[0] == "reject-server").ConfigureAwait(false);
        if (args.Length == 2 &&
            string.Equals(args[0], "client", StringComparison.Ordinal) &&
            int.TryParse(args[1], out var port))
        {
            return await RunClientAsync(port).ConfigureAwait(false);
        }

        Console.Error.WriteLine("Usage: <server | reject-server | client PORT>");
        return 2;
    }

    private static async Task<int> RunServerAsync(bool reject)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback);
#if SHARPLINK_2 || SHARPLINK_3
        using var evidence = new ProtocolEvidence();
        builder.UseLoggerFactory(evidence);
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
#if SHARPLINK_2 || SHARPLINK_3
            if (reject)
            {
                if (!evidence.SawInvalidMagic)
                    throw new InvalidOperationException("Missing published server invalid_magic event.");
                Console.WriteLine("SERVER_REJECT invalid_magic");
            }
#endif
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
        await using var client = ClientBuilder.Create()
            .DisableRequestTimeout()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .Build();
        try
        {
            try
            {
                await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
            }
#if SHARPLINK_2 || SHARPLINK_3
            // Published v2 parsers cannot decode the v3 error frame. The package
            // gate independently reads the actual rejection before forwarding it.
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation &&
                error.Message.StartsWith("Invalid Protocol v2 frame magic 0x8A;", StringComparison.Ordinal))
            {
                Console.WriteLine("CONNECT_REJECT ProtocolViolation 0x8A");
                return 12;
            }
#else
            // A v2 server closes without a response, after logging invalid_magic.
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ConnectionClosed &&
                error.Message == "Server disconnected during handshake.")
            {
                Console.WriteLine("CONNECT_REJECT ConnectionClosed handshake");
                return 12;
            }
#endif
            Console.WriteLine("CONNECT_OK");
#if SHARPLINK_2
            var service = client.Get<ICrossVersionService>();
#elif SHARPLINK_3
            var proxy = client.CreateProxy<ICrossVersionService>();
            await proxy.PrepareAsync(TimeSpan.FromSeconds(5), timeout.Token).ConfigureAwait(false);
            var service = proxy.Service;
#else
            var connections = client.GetDiagnosticSnapshot().Topology.Connections;
            var capabilities = connections.Select(connection => connection.Negotiation.Capabilities).Distinct().Single();
            Console.WriteLine($"CAPABILITIES {capabilities}");
            var service = client.GetProxy<ICrossVersionService>();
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

#if SHARPLINK_2 || SHARPLINK_3
// Event 1106 and its bounded reason are part of each published server's log contract.
internal sealed class ProtocolEvidence : ILoggerFactory, ILogger
{
    private int _invalidMagic;
    internal bool SawInvalidMagic => Volatile.Read(ref _invalidMagic) != 0;
    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (level == LogLevel.Warning && id.Id == LogEvents.Connection.ProtocolViolation &&
            formatter(state, exception).Contains("(invalid_magic)", StringComparison.Ordinal))
            Volatile.Write(ref _invalidMagic, 1);
    }
}
#endif
