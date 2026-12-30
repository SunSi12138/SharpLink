using System.Text.Json;
using SharpLink.Cli;
using SharpLink.DynamicClient;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

public sealed class PortableEvent
{
    [RpcMember(1)] public PortableTimestamp At { get; set; }
    [RpcMember(2)] public PortableUuid? Id { get; set; }
}

[RpcContract, SharpLinkDiscoverable]
public interface IPortableScalars : IService
{
    [NonCancellable] ValueTask<PortableEvent> CreateAsync(PortableTimestamp at, PortableUuid id);
    [NonCancellable] ValueTask<PortableTimestamp> ReadTimeAsync(PortableEvent item);
    [NonCancellable] ValueTask<PortableUuid?> FirstAsync(PortableUuid[] ids);
}

public sealed partial class SchemaDiscoveryTests
{
    private sealed class PortableService : IPortableScalars
    {
        public ValueTask<PortableEvent> CreateAsync(PortableTimestamp at, PortableUuid id)
            => ValueTask.FromResult(new PortableEvent { At = at, Id = id });

        public ValueTask<PortableTimestamp> ReadTimeAsync(PortableEvent item) => ValueTask.FromResult(item.At);

        public ValueTask<PortableUuid?> FirstAsync(PortableUuid[] ids)
            => ValueTask.FromResult<PortableUuid?>(ids.Length == 0 ? null : ids[0]);
    }

    [Test]
    public void PullReconstructsVerifiedPortableSignaturesAndTaggedFields()
    {
        var schema = SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<IPortableScalars>());
        Check(schema.Types.Single(t => t.Kind == SchemaTypeKind.Timestamp).IsPortable &&
            schema.Types.Single(t => t.Kind == SchemaTypeKind.Uuid).IsPortable,
            "Expected portable timestamp and UUID leaves.");
        var source = ContractSource.Generate(schema);
        Check(source.Contains("global::SharpLink.Abstractions.PortableTimestamp at", StringComparison.Ordinal) &&
            source.Contains("global::SharpLink.Abstractions.PortableUuid[] ids", StringComparison.Ordinal) &&
            source.Contains("global::SharpLink.Abstractions.PortableUuid? Id", StringComparison.Ordinal),
            "CLI pull must preserve the portable codecs in arguments, arrays and DTOs.");
    }

    [Test]
    public async Task NativeAndJsonClientsExchangePortableScalarsOverTcp()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var builder = Server().ReplaceService<IPortableScalars>(new PortableService())
            .EnableSchemaIntrospection(options =>
            {
                options.Authorize = static identity => identity.HasScope("schema.read");
                options.Allow<IPortableScalars>();
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = Client(port);
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);

        var at = new PortableTimestamp(DateTime.UnixEpoch.AddTicks(1));
        var id = new PortableUuid(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        var native = client.GetProxy<IPortableScalars>();
        var item = await native.CreateAsync(at, id).AsTask().WaitAsync(ct);
        Check(item.Id == id && item.At.Value.Kind == DateTimeKind.Utc &&
              await native.ReadTimeAsync(item).AsTask().WaitAsync(ct) == at, "Native DTO round-trip failed.");
        Check(await native.FirstAsync([]).AsTask().WaitAsync(ct) is null, "Expected a null scalar.");

        var remote = await SharpLinkDynamicClient.CreateAsync(client, nameof(IPortableScalars), ct);
        var result = await remote.InvokeAsync(nameof(IPortableScalars.CreateAsync),
            """["1970-01-01T00:00:00.0000001Z","00112233-4455-6677-8899-aabbccddeeff"]"""u8.ToArray(),
            cancellationToken: ct);
        using var json = JsonDocument.Parse(result);
        Check(json.RootElement.GetProperty("At").GetString() == "1970-01-01T00:00:00.0000001Z" &&
            json.RootElement.GetProperty("Id").GetGuid() == id.Value, "JSON and native DTO layouts differ.");
        var first = await remote.InvokeAsync(nameof(IPortableScalars.FirstAsync),
            """[["00112233-4455-6677-8899-aabbccddeeff"]]"""u8.ToArray(), cancellationToken: ct);
        Check(first.AsSpan().SequenceEqual("\"00112233-4455-6677-8899-aabbccddeeff\""u8),
            "Generated array or nullable UUID layout differs.");
    }
}
