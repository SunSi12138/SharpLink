using Microsoft.Extensions.Hosting;
using SharpLink.Abstractions;
using SharpLink.Hosting;
using System.Net;

namespace SharpLink.PackageSmoke;

internal static class PackagedBuilderDisposalProbe
{
    internal static void Run()
    {
        var app = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var listener = new Transport();
        var direct = new Transport();
        var child = new Transport();
        using (var server = app.Services.AddSharpLinkServer(b => b.UseTransport(listener)))
        using (var client = app.Services.AddSharpLinkClient(b => b.UseTransport(direct)))
        using (var coordinator = app.Services.AddSharpLinkMultiClusterClient(b =>
            b.AddCluster("unstarted", c => c.UseTransport(child), s => s.AllowDynamicContracts = true)))
        using (var host = app.Build())
        {
            // Abandon startup without resolving the hosted services.
        }

        if (listener.Disposals != 1 || direct.Disposals != 1 || child.Disposals != 1)
            throw new InvalidOperationException("A packaged builder did not release its unbuilt transport exactly once.");
        Console.WriteLine("PACKAGE_ABANDONED_BUILDERS_PASS");
    }

    private sealed class Transport : IClientTransportFactory, IServerTransportListener
    {
        internal int Disposals { get; private set; }
        public EndPoint? LocalEndPoint => null;

        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Disposals++;
        }
    }
}
