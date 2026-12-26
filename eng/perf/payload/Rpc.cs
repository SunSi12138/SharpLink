using System.Buffers;
using System.Net;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Compression.Zstd;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.PayloadBenchmarks;

internal static class Rpc
{
    internal static async Task MeasureAsync<T>(Measurement run, string transport, bool compress,
        string shape, Func<IPayloadRpc, ValueTask<T>> echo, Func<T, bool> valid)
    {
        // Negotiate the same capability in both arms. Only request sending changes.
        var sender = new Probe();
        var receiver = new Probe();
        var serverBuilder = SharpLinkServerBuilder.Create()
            .UseRuntime(o => o.Compression.Providers.Add(receiver))
            .UseResponseCompressionPolicy(new SharpLinkCompressionSendPolicy { Enabled = false });
        var clientBuilder = SharpClientBuilder.Create()
            .DisableRequestTimeout()
            .UseRuntime(o => o.Compression.Providers.Add(sender))
            .UseRequestCompressionPolicy(new SharpLinkCompressionSendPolicy
            {
                Enabled = compress, MinimumPayloadBytes = 256
            });
        var name = $"payload-{Guid.NewGuid():N}";
        switch (transport)
        {
            case "tcp":
                serverBuilder.UseTcp(0, IPAddress.Loopback);
                var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
                clientBuilder.UseTcp(IPAddress.Loopback.ToString(), port);
                break;
            case "namedpipe":
                serverBuilder.UseNamedPipe(name);
                clientBuilder.UseNamedPipe(name);
                break;
            case "sharedmemory":
                serverBuilder.UseSharedMemory(name);
                clientBuilder.UseSharedMemory(name);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(transport));
        }

        await using var server = serverBuilder.Build();
        await using var client = clientBuilder.Build();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await server.StartAsync(startup.Token);
        await client.ConnectAsync(startup.Token);
        var proxy = client.CreateProxy<IPayloadRpc>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(10), startup.Token);
        var service = proxy.Service;
        await run.MeasureAsync(() => echo(service), valid, CheckCompression);

        object CheckCompression(int count)
        {
            var request = sender.Take();
            var response = receiver.Take();
            int attempts = compress && shape != "int" ? count : 0;
            int decoded = shape.StartsWith("random-", StringComparison.Ordinal) ? 0 : attempts;
            if (request.Attempts != attempts || response.Decoded != decoded ||
                response.Attempts != 0 || request.Decoded != 0)
                throw new InvalidDataException($"Unexpected Zstd activity for {shape}: {request} / {response}.");
            return new { client = request, server = response };
        }
    }

    private sealed class Probe : ISharpLinkCompressionProvider
    {
        private readonly SharpLinkZstdCompressionProvider _provider = new();
        private int _attempts, _decoded;
        private long _inputBytes, _decodedInputBytes;
        public string WireProfile => _provider.WireProfile;

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output,
            int maxOutputBytes, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _attempts);
            Interlocked.Add(ref _inputBytes, input.Length);
            return _provider.TryCompress(input, output, maxOutputBytes, cancellationToken);
        }

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output,
            int maxOutputBytes, CancellationToken cancellationToken = default)
        {
            _provider.Decompress(input, output, maxOutputBytes, cancellationToken);
            Interlocked.Increment(ref _decoded);
            Interlocked.Add(ref _decodedInputBytes, input.Length);
        }

        internal Counters Take() => new(Interlocked.Exchange(ref _attempts, 0),
            Interlocked.Exchange(ref _inputBytes, 0), Interlocked.Exchange(ref _decoded, 0),
            Interlocked.Exchange(ref _decodedInputBytes, 0));
    }

    internal readonly record struct Counters(int Attempts, long InputBytes, int Decoded, long DecodedInputBytes);
}
