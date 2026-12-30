using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharpLink.Abstractions;
using SharpLink.Hosting;
using SharpLink.Runtime;

namespace SharpLink.PackageSmoke;

/// <summary>Runs the package consumer's public Hosting, transport and codec seams together.</summary>
internal static class PackagedHostingExtensionSmoke
{
    internal static async Task RunAsync(CancellationToken cancellationToken)
    {
        PackagedBuilderDisposalProbe.Run();
        var serverTransport = new ConsumerServerTransport(
            new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)));
        var endpoint = serverTransport.LocalEndPoint
            ?? throw new InvalidOperationException("The external listener did not expose its bound endpoint.");
        var clientTransport = new ConsumerClientTransport(new SocketClientTransportFactory(endpoint));

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var trace = new ConcurrentQueue<string>();
        var serverHooks = new ConsumerHooks("server", trace);
        var clientHooks = new ConsumerHooks("client", trace);
        builder.Services.AddSharpLinkServer(server => server.UseTransport(serverTransport)
            .AddInterceptor(SharpLinkInterceptorRegistration.Request(serverHooks))
            .AddInterceptor(serverHooks)
            .AddInterceptor(SharpLinkInterceptorRegistration.Response(serverHooks)));
        builder.Services.AddSharpLinkClient(client => client.DisableRequestTimeout().UseTransport(clientTransport)
            .AddInterceptor(SharpLinkInterceptorRegistration.Request(clientHooks))
            .AddInterceptor(clientHooks)
            .AddInterceptor(SharpLinkInterceptorRegistration.Response(clientHooks)));
        using var host = builder.Build();
        try
        {
            await host.StartAsync(cancellationToken);
            var accessor = host.Services.GetRequiredService<ISharpLinkClientAccessor>();
            var client = await accessor.GetClientAsync(cancellationToken);
            _ = await client.WaitForReadinessAsync(1, cancellationToken);
            var serverReadiness = host.Services.GetRequiredService<ISharpLinkServerReadiness>();
            if (serverReadiness.Status != SharpLinkHealthStatus.Ready)
                throw new InvalidOperationException("The packaged SharpLink server was not ready after Host.StartAsync.");

            var contract = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
                .Single(manifest => manifest.OwnerAssembly == typeof(IPackageSmokeService).Assembly)
                .Contracts.Single(candidate => candidate.ContractType == typeof(IPackageSmokeService));
            var channel = client.CreateContractChannel(client.GetLocalContract<IPackageSmokeService>());
            await channel.PrepareAsync(TimeSpan.FromSeconds(5), cancellationToken);

            // Keep the generator's argument envelope and wrap only the owner-selected value codec.
            var codecs = new ConsumerCodecProvider(
                RpcGeneratedCodecResolver.GetProvider(channel.RuntimeContext, typeof(IPackageSmokeService).Assembly));
            var proxy = (IPackageSmokeService)contract.ProxyFactory(channel, codecs);
            var request = new PackageSmokeEnvelope
            {
                Name = "hosted external codec",
                Address = new PackageSmokeAddress { City = "Loopback", PostalCode = 42 },
                Values = [3, 5, 8],
            };
            var response = await proxy.EchoAsync(request).AsTask().WaitAsync(cancellationToken);
            if (!trace.SequenceEqual(["client.request", "client.in", "server.request", "server.in",
                    "server.response", "server.out", "client.response", "client.out"]) ||
                request.Name != "hosted external codec" ||
                response.Name != request.Name + "/client.request/server.request/server.response/client.response")
            {
                throw new InvalidOperationException("Incorrect packaged typed interceptor chain: " + string.Join(", ", trace));
            }

            if (response.Address.City != request.Address.City ||
                response.Address.PostalCode != request.Address.PostalCode ||
                !response.Values.SequenceEqual(request.Values) ||
                codecs.PayloadCodec.Serialized != 1 || codecs.PayloadCodec.Deserialized != 1 ||
                clientTransport.Opened == 0 || serverTransport.Opened == 0)
            {
                throw new InvalidOperationException("Packaged Hosting, transport or codec did not complete the public RPC.");
            }
        }
        finally
        {
            // Let the host stop its original owners; do not dispose the connections independently.
            await host.StopAsync(CancellationToken.None);
        }

        if (clientTransport.Disposed != clientTransport.Opened ||
            serverTransport.Disposed != serverTransport.Opened)
        {
            throw new InvalidOperationException("Host.StopAsync did not dispose the extension-owned connections exactly once.");
        }

        Console.WriteLine("PACKAGE_HOSTING_EXTENSION_SMOKE_PASS");
        Console.WriteLine("PACKAGE_TYPED_INTERCEPTORS_PASS hooks=both stages=8");
    }

    private sealed class ConsumerHooks(string side, ConcurrentQueue<string> trace) :
        ISharpLinkInterceptor
    {
        public TRequest OnRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context)
            => Transform(request, "request");

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            trace.Enqueue(side + ".in");
            var response = await next.InvokeAsync(request).ConfigureAwait(false);
            trace.Enqueue(side + ".out");
            return response;
        }

        public TResponse OnResponse<TResponse>(TResponse response, SharpLinkUnaryCallContext context)
            => Transform(response, "response");

        private T Transform<T>(T value, string stage)
        {
            if (typeof(T) != typeof(PackageSmokeEnvelope) || value is not PackageSmokeEnvelope envelope)
                throw new InvalidOperationException("The single DTO must reach the typed hook without a wrapper.");
            var step = side + "." + stage;
            trace.Enqueue(step);
            return (T)(object)new PackageSmokeEnvelope
            {
                Name = envelope.Name + "/" + step,
                Address = envelope.Address,
                Values = envelope.Values,
            };
        }
    }

    private sealed class ConsumerClientTransport(SocketClientTransportFactory inner) : IClientTransportFactory
    {
        private int _opened;
        private int _disposed;

        internal int Opened => Volatile.Read(ref _opened);
        internal int Disposed => Volatile.Read(ref _disposed);

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var connection = await inner.ConnectAsync(cancellationToken);
            Interlocked.Increment(ref _opened);
            return new ConsumerConnection(connection, () => Interlocked.Increment(ref _disposed));
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class ConsumerServerTransport(SocketServerTransportListener inner) : IServerTransportListener
    {
        private int _opened;
        private int _disposed;

        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        internal int Opened => Volatile.Read(ref _opened);
        internal int Disposed => Volatile.Read(ref _disposed);

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            var connection = await inner.AcceptAsync(cancellationToken);
            Interlocked.Increment(ref _opened);
            return new ConsumerConnection(connection, () => Interlocked.Increment(ref _disposed));
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class ConsumerConnection(ITransportConnection inner, Action onDisposed) : ITransportConnection
    {
        public string Id => inner.Id;
        public PipeReader Input => inner.Input;
        public PipeWriter Output => inner.Output;
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            onDisposed();
        }
    }

    private sealed class ConsumerCodecProvider(IRpcCodecProvider inner) : IRpcCodecProvider
    {
        internal ConsumerCodec<PackageSmokeEnvelope> PayloadCodec { get; } =
            new(inner.GetCodec<PackageSmokeEnvelope>());

        public IRpcCodec<T> GetCodec<T>() =>
            typeof(T) == typeof(PackageSmokeEnvelope) ? (IRpcCodec<T>)(object)PayloadCodec : inner.GetCodec<T>();
    }

    private sealed class ConsumerCodec<T>(IRpcCodec<T> inner) : IRpcCodec<T>
    {
        private int _serialized;
        private int _deserialized;

        internal int Serialized => Volatile.Read(ref _serialized);
        internal int Deserialized => Volatile.Read(ref _deserialized);

        public void Serialize(in T value, IBufferWriter<byte> buffer)
        {
            Interlocked.Increment(ref _serialized);
            inner.Serialize(in value, buffer);
        }

        public T? Deserialize(in ReadOnlySequence<byte> buffer)
        {
            Interlocked.Increment(ref _deserialized);
            return inner.Deserialize(in buffer);
        }
    }
}
