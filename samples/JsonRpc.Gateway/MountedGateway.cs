using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using SharpLink.Abstractions;
using SharpLink.Interop.JsonRpc;
using SharpLink;

namespace JsonRpc.Gateway;

internal static class MountedGateway
{
    private const string Contract = "JsonRpc.Gateway.IQuotes";

    internal static async Task RunAsync(JsonRpcBridgeOptions external, int port,
        Func<JsonRpcBridgeDispatcher, Task>? rollover = null)
    {
        // The native connection has its own credential. Neither the token nor the
        // ephemeral TCP port is supplied by the external JSON caller.
        var secret = RandomNumberGenerator.GetBytes(32);
        await using var server = SharpLinkNode.CreateBuilder()
            .ListenTcp("backend", IPAddress.Loopback, 0)
            .AllowDiscovery("backend")
            .Authenticate("backend", SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
                CryptographicOperations.FixedTimeEquals(request.Payload.Span, secret)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("gateway", scopes: ["quotes"]))
                    : SharpLinkAuthenticationResult.Reject())))
            .Build();
        await using var service = await server.CreateServiceAsync<IQuotes>(
            new Quotes(), Expose.On("backend").RequireScope("quotes"));
        await server.StartAsync();
        var backendPort = ((IPEndPoint)server.GetLocalEndPoint("backend")!).Port;

        // No generated proxy or local JSON service registration can satisfy a request.
        await using var client = SharpLinkNode.CreateBuilder()
            .DialTcp("upstream", "127.0.0.1", backendPort)
            .UseCredentials("upstream", SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(secret)))
            .UseGeneratedManifests([])
            .Build();
        await client.StartAsync();
        await using var session = await client.OpenSessionAsync("upstream");

        if (rollover is not null)
        {
            // This one-shot price change is available only on an authenticated local pipe.
            var first = new PriceBook(2);
            await using var book = await server.CreateServiceAsync<IPriceBook>(
                first, Expose.On("backend").RequireScope("quotes"));
            Task? retired = null;
            first.Publish = async ct =>
            {
                var change = await book.ReplaceServiceAsync(new PriceBook(3), cancellationToken: ct);
                retired = change.Retirement.WhenReleased;
                await service.RemoveServiceAsync(cancellationToken: ct);
            };
            await using var pipe = new JsonRpcBridgeDispatcher(external);
            await pipe.MountSchemasAsync(session, [Contract, "JsonRpc.Gateway.IPriceBook"]);
            await rollover(pipe);
            if (retired is null) throw new InvalidOperationException("No price change was published.");
            await retired.WaitAsync(TimeSpan.FromSeconds(5));
            return;
        }

        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            Authenticator = external.Authenticator,
            ExtractCredentials = external.ExtractCredentials,
            ConfigureAdmission = external.ConfigureAdmission,
            RequestTimeout = external.RequestTimeout,
            MaxBatchSize = external.MaxBatchSize,
            StreamWindow = external.StreamWindow,
            EnableSchemaIntrospection = true,
            CanDiscover = static (identity, name) => identity?.Subject == "sample" && name == Contract,
            Authorize = static (identity, method) => identity?.Subject == "sample" &&
                (method is "sharplink.capabilities" or "sharplink.schema.list" or "sharplink.schema.get" or "sharplink.schema.methods" ||
                 method == Contract + ".TotalAsync" || method == Contract + ".WatchAsync")
        });
        await gateway.MountSchemasAsync(session, [Contract]);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(listener => listener.Listen(IPAddress.Loopback, port));
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapSharpLinkJsonRpc(gateway);
        await app.StartAsync();
        Console.WriteLine($"JSONRPC_MOUNT DynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}");
        Console.WriteLine($"JSONRPC_READY {app.Urls.Single()}");
        await app.WaitForShutdownAsync();
    }
}
