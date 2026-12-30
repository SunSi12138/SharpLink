using System.Text.Json;
using SharpLink.DynamicClient;

namespace SharpLink.IntegrationTests;

public sealed class SchemaRequiredBox<T>
{
    [RpcRequired, RpcMember(1)] public T Value { get; set; } = default!;
}

public sealed class SchemaNullableBox<T> where T : class?
{
    [RpcMember(1)] public required T? Value { get; set; }
}

[RpcContract, SharpLinkDiscoverable]
public interface ISchemaRequiredBoxes : IService
{
    [NonCancellable]
    ValueTask<SchemaNullableBox<string?>> EchoAsync(SchemaRequiredBox<string> strict,
        SchemaNullableBox<string> first, SchemaNullableBox<string?> second);
}

public sealed partial class SchemaDiscoveryTests
{
    private sealed class RequiredBoxService : ISchemaRequiredBoxes
    {
        public int Calls { get; private set; }

        public ValueTask<SchemaNullableBox<string?>> EchoAsync(SchemaRequiredBox<string> strict,
            SchemaNullableBox<string> first, SchemaNullableBox<string?> second)
        {
            Calls++;
            Check(strict.Value == "keep" && first.Value is null, "Required fields did not survive decoding.");
            return ValueTask.FromResult(second);
        }
    }

    [Test]
    public async Task RequiredMembersWithConsistentNullPoliciesRoundTrip()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var service = new RequiredBoxService();
        var builder = Server().ReplaceService<ISchemaRequiredBoxes>(service)
            .EnableSchemaIntrospection(options =>
            {
                options.Authorize = static identity => identity.HasScope("schema.read");
                options.Allow<ISchemaRequiredBoxes>();
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = Client(port);
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var remote = await SharpLinkDynamicClient.CreateAsync(client, nameof(ISchemaRequiredBoxes), ct);
        var types = remote.Schema.Types;
        foreach (var argument in types[remote.Schema.Methods.Single().RequestTypeIndex].Fields!)
        {
            var value = types[argument.TypeIndex].Fields!.Single();
            Check(value.IsRequired && value.IsNullable == (argument.Name != "strict"),
                "Required presence and null rejection are separate rules.");
        }

        var valid = """[{"Value":"keep"},{"Value":null},{"Value":null}]"""u8.ToArray();
        using var result = JsonDocument.Parse(await remote.InvokeAsync("EchoAsync", valid, cancellationToken: ct));
        Check(result.RootElement.GetProperty("Value").ValueKind == JsonValueKind.Null,
            "A present required nullable value must survive the generated response codec.");
        var missing = """[{"Value":"keep"},{},{"Value":null}]"""u8.ToArray();
        var invalid = """[{"Value":null},{"Value":null},{"Value":null}]"""u8.ToArray();
        foreach (var body in new[] { missing, invalid })
            await ExpectAsync(remote.InvokeAsync("EchoAsync", body, cancellationToken: ct).AsTask(),
                SharpLinkErrorCode.InvalidArgument, ct);
        Check(service.Calls == 1, "Invalid fields must not reach the service.");
    }
}
