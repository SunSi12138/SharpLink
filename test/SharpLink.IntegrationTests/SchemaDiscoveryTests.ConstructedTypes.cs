using System.Text.Json;
using SharpLink.Cli;
using SharpLink.DynamicClient;

namespace SharpLink.IntegrationTests;

public static class SchemaContainer
{
    [RpcContract, SharpLinkDiscoverable]
    public interface IEcho : IService
    {
        [NonCancellable] ValueTask<int> EchoAsync(int value);
    }
}

public sealed class SchemaBox<T>
{
    [RpcMember(1)] public T Value { get; set; } = default!;
}

[RpcContract, SharpLinkDiscoverable]
public interface ISchemaBoxes : IService
{
    [NonCancellable] ValueTask<SchemaBox<string?>> OptionalFirstAsync(SchemaBox<string?> optional, SchemaBox<string> strict);
    [NonCancellable] ValueTask<SchemaBox<string?>> StrictFirstAsync(SchemaBox<string> strict, SchemaBox<string?> optional);
}

public sealed partial class SchemaDiscoveryTests
{
    private sealed class NestedEcho : SchemaContainer.IEcho
    {
        public ValueTask<int> EchoAsync(int value) => ValueTask.FromResult(value + 1);
    }

    private sealed class BoxService : ISchemaBoxes
    {
        public int Calls { get; private set; }

        public ValueTask<SchemaBox<string?>> OptionalFirstAsync(SchemaBox<string?> optional, SchemaBox<string> strict)
        {
            Calls++;
            Check(strict.Value == "keep", "The non-null field must survive the generated codec.");
            return ValueTask.FromResult(optional);
        }

        public ValueTask<SchemaBox<string?>> StrictFirstAsync(SchemaBox<string> strict, SchemaBox<string?> optional)
            => OptionalFirstAsync(optional, strict);
    }

    [Test]
    public async Task NestedInterfaceUsesTheManifestNameForPullAndInvocation()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var builder = Server().ReplaceService<SchemaContainer.IEcho>(new NestedEcho())
            .EnableSchemaIntrospection(options =>
            {
                options.Authorize = static identity => identity.HasScope("schema.read");
                options.Allow<SchemaContainer.IEcho>();
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = Client(port);
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        const string scope = "SharpLink.IntegrationTests.SchemaContainer";
        var entry = (await client.ListSchemasAsync(ct)).Single();
        Check(entry.ContractName == scope + ".IEcho", "The registry includes the containing type.");
        var remote = await SharpLinkDynamicClient.CreateAsync(client, entry.ContractName, ct);
        var schema = remote.Schema;
        Check(schema.Namespace == scope && schema.ContractName == "IEcho" && schema.ContractId == entry.ContractId,
            "The public name must reconstruct the exact manifest identity.");
        var source = ContractSource.Generate(schema);
        Check(source.Contains("namespace " + scope, StringComparison.Ordinal) &&
              source.Contains("public interface IEcho ", StringComparison.Ordinal), "Pull must preserve the wire name.");
        var response = await remote.InvokeAsync("EchoAsync", "[41]"u8.ToArray(), cancellationToken: ct);
        Check(response.AsSpan().SequenceEqual("42"u8), "Nested service invocation failed.");
    }

    [Test]
    [Arguments("OptionalFirstAsync")]
    [Arguments("StrictFirstAsync")]
    public async Task ConstructedBoxMembersEnforceNullabilityOnTheWire(string methodName)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var service = new BoxService();
        var builder = Server().ReplaceService<ISchemaBoxes>(service)
            .EnableSchemaIntrospection(options =>
            {
                options.Authorize = static identity => identity.HasScope("schema.read");
                options.Allow<ISchemaBoxes>();
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = Client(port);
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var remote = await SharpLinkDynamicClient.CreateAsync(client, nameof(ISchemaBoxes), ct);
        var method = remote.Schema.Methods.Single(m => m.Name == methodName);
        var types = remote.Schema.Types;
        foreach (var argument in types[method.RequestTypeIndex].Fields!)
        {
            var member = types[argument.TypeIndex].Fields!.Single();
            Check(member.Name == "Value" && member.IsNullable == (argument.Name == "optional"),
                "One CLR codec must describe each constructed member at its own use site.");
        }
        var valid = """{"strict":{"Value":"keep"},"optional":{"Value":null}}"""u8.ToArray();
        using var result = JsonDocument.Parse(await remote.InvokeAsync(methodName, valid, cancellationToken: ct));
        Check(result.RootElement.GetProperty("Value").ValueKind == JsonValueKind.Null && service.Calls == 1,
            "A nullable field must survive the native request and response.");
        var invalid = """{"strict":{"Value":null},"optional":{"Value":"keep"}}"""u8.ToArray();
        await ExpectAsync(remote.InvokeAsync(methodName, invalid, cancellationToken: ct).AsTask(),
            SharpLinkErrorCode.InvalidArgument, ct);
        Check(service.Calls == 1, "Reject the non-nullable field before invoking the service.");
    }
}
