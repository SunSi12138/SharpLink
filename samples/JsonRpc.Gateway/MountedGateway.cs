using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.DynamicClient;
using SharpLink.Interop.JsonRpc;
using SharpLink.Server;

namespace JsonRpc.Gateway;

internal static class MountedGateway
{
    private const string Contract = "JsonRpc.Gateway.IQuotes";

    internal static async Task RunAsync(JsonRpcBridgeOptions external, int port)
    {
        // The native connection has its own credential. Neither the token nor the
        // ephemeral TCP port is supplied by the external JSON caller.
        var secret = RandomNumberGenerator.GetBytes(32);
        var backend = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IQuotes>(new Quotes())
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
                CryptographicOperations.FixedTimeEquals(request.Payload.Span, secret)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("gateway"))
                    : SharpLinkAuthenticationResult.Reject())))
            .EnableSchemaIntrospection(options =>
            {
                options.Authorize = static identity => identity.Subject == "gateway";
                options.Allow<IQuotes>();
            });
        var backendPort = ((IPEndPoint)backend.Transport!.LocalEndPoint!).Port;
        await using var server = backend.Build();
        await server.StartAsync();

        // No generated proxy or local JSON service registration can satisfy a request.
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", backendPort)
            .UseRequestTimeout(TimeSpan.FromSeconds(10))
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(secret)))
            .BuildSchemaOnlyClient();
        await client.ConnectAsync();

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
                (method is "sharplink.schema.list" or "sharplink.schema.get" or "sharplink.schema.methods" ||
                 method == Contract + ".TotalAsync" || method == Contract + ".WatchAsync")
        });
        await gateway.MountSchemasAsync(client, [Contract]);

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
