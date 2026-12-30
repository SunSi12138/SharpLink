using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

[RpcContract, SharpLinkDiscoverable]
public interface ISchemaShortNameProbe : IService
{
    [NonCancellable] ValueTask<int> IdentifyAsync();
}

namespace SharpLink.IntegrationTests.Shop
{
    [RpcContract, SharpLinkDiscoverable]
    public interface ISchemaShortNameProbe : IService
    {
        [NonCancellable] ValueTask<int> IdentifyAsync();
    }
}

namespace SharpLink.IntegrationTests.Depot
{
    [RpcContract, SharpLinkDiscoverable]
    public interface ISchemaShortNameProbe : IService
    {
        [NonCancellable] ValueTask<int> IdentifyAsync();
    }
}

namespace SharpLink.IntegrationTests
{
    public sealed partial class SchemaDiscoveryTests
    {
        private sealed class NamedService(int value) :
            global::ISchemaShortNameProbe, Shop.ISchemaShortNameProbe, Depot.ISchemaShortNameProbe
        {
            public ValueTask<int> IdentifyAsync() => ValueTask.FromResult(value);
        }

        [Test]
        public async Task ShortContractNamesMustRemainUniqueAcrossAllVisibleNamespaces()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = guard.Token;
            await VerifyAsync(shop: true, root: false, depot: false);
            await VerifyAsync(shop: true, root: true, depot: false);
            await VerifyAsync(shop: true, root: false, depot: true);
            await VerifyAsync(shop: false, root: true, depot: false);

            async Task VerifyAsync(bool shop, bool root, bool depot)
            {
                var builder = Server()
                    .ReplaceService<Shop.ISchemaShortNameProbe>(new NamedService(1))
                    .ReplaceService<global::ISchemaShortNameProbe>(new NamedService(2))
                    .ReplaceService<Depot.ISchemaShortNameProbe>(new NamedService(3))
                    .EnableSchemaIntrospection(options =>
                    {
                        options.Authorize = static identity => identity.HasScope("schema.read");
                        if (shop) options.Allow<Shop.ISchemaShortNameProbe>();
                        if (root) options.Allow<global::ISchemaShortNameProbe>();
                        if (depot) options.Allow<Depot.ISchemaShortNameProbe>();
                    });
                var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
                await using var server = builder.Build();
                await using var client = Client(port);
                await server.StartAsync(ct);
                await client.ConnectAsync(ct);

                const string name = nameof(ISchemaShortNameProbe);
                var lookup = SharpLinkDynamicClient.CreateAsync(client, name, ct);
                if (shop && (root || depot))
                    await ExpectAsync(lookup.AsTask(), SharpLinkErrorCode.InvalidArgument, ct);
                else
                {
                    var response = await (await lookup).InvokeAsync("IdentifyAsync", cancellationToken: ct);
                    Check(response.AsSpan().SequenceEqual(shop ? "1"u8 : "2"u8), "Unexpected unique short name target.");
                }

                if (shop)
                {
                    var qualified = await SharpLinkDynamicClient.CreateAsync(client, typeof(Shop.ISchemaShortNameProbe).FullName!, ct);
                    var response = await qualified.InvokeAsync("IdentifyAsync", cancellationToken: ct);
                    Check(response.AsSpan().SequenceEqual("1"u8), "The qualified name must select the shop.");
                    await ExpectAsync(SharpLinkDynamicClient.CreateAsync(client, "Shop." + name, ct).AsTask(),
                        SharpLinkErrorCode.NotFound, ct);
                }
                if (shop && root)
                {
                    var globalEntry = (await client.ListSchemasAsync(ct)).Single(entry => entry.ContractName == name);
                    var byId = await SharpLinkDynamicClient.CreateAsync(client, globalEntry.ContractId, ct);
                    var response = await byId.InvokeAsync("IdentifyAsync", cancellationToken: ct);
                    Check(response.AsSpan().SequenceEqual("2"u8), "The global contract must remain callable by ID.");
                    var document = await client.GetSchemaAsync(globalEntry.ContractId, ct);
                    using var emit = new SharpLinkEmitClient(SharpLinkDynamicClient.Create(client, document));
                    Check(await emit.InvokeAsync("IdentifyAsync", cancellationToken: ct) is 2,
                        "Emit must use the exact contract selected by the document.");
                }
            }
        }
    }
}
