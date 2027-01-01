using System.Collections.Immutable;
using System.Text;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

public sealed class SchemaArrayEnvelope
{
    [RpcMember(1)] public ImmutableArray<int> Numbers { get; set; }
    [RpcMember(2)] public ImmutableArray<string?> Labels { get; set; }
    [RpcMember(3)] public ImmutableArray<byte> Bytes { get; set; }
    [RpcMember(4)] public int[] Strict { get; set; } = [];
}

[RpcContract, SharpLinkDiscoverable]
public interface ISchemaArrays : IService
{
    [NonCancellable] ValueTask<ImmutableArray<int>> GetAsync();
    [NonCancellable] ValueTask<ImmutableArray<string?>> EchoAsync(ImmutableArray<string?> items);
    [NonCancellable] ValueTask<ImmutableArray<byte>> BytesAsync(ImmutableArray<byte> items);
    [NonCancellable] ValueTask<SchemaArrayEnvelope> CopyAsync(SchemaArrayEnvelope item);
    [NonCancellable] IAsyncEnumerable<ImmutableArray<int>> RelayAsync(IAsyncEnumerable<ImmutableArray<int>> items);
    [NonCancellable] IAsyncEnumerable<int[]> StrictRelayAsync(IAsyncEnumerable<int[]> items);
}

// Keep this contract free of other CLR extensions that would already prevent strict binding.
[RpcContract, SharpLinkDiscoverable]
public interface IDefaultArrayResult : IService
{
    [NonCancellable] ValueTask<ImmutableArray<int>> GetAsync();
}

public sealed partial class SchemaDiscoveryTests
{
    private sealed class ArrayService : ISchemaArrays, IDefaultArrayResult
    {
        public ValueTask<ImmutableArray<int>> GetAsync() => ValueTask.FromResult(default(ImmutableArray<int>));
        public ValueTask<ImmutableArray<string?>> EchoAsync(ImmutableArray<string?> items) => ValueTask.FromResult(items);
        public ValueTask<ImmutableArray<byte>> BytesAsync(ImmutableArray<byte> items) => ValueTask.FromResult(items);
        public ValueTask<SchemaArrayEnvelope> CopyAsync(SchemaArrayEnvelope item) => ValueTask.FromResult(item);
        public IAsyncEnumerable<ImmutableArray<int>> RelayAsync(IAsyncEnumerable<ImmutableArray<int>> items) => items;
        public IAsyncEnumerable<int[]> StrictRelayAsync(IAsyncEnumerable<int[]> items) => items;
    }

    [Test]
    public async Task ImmutableArrayResultAlonePreventsPortableBinding()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var builder = Server(authenticated: false).ReplaceService<IDefaultArrayResult>(new ArrayService());
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().UseProtocol(options => options.RequirePortableWireProfile = true)
            .RequireContract<IDefaultArrayResult>().Build();
        await ExpectAsync(client.ConnectAsync(ct).AsTask(), SharpLinkErrorCode.FailedPrecondition, ct);
    }

    [Test]
    public void GeneratedImmutableArraysAndTheirArgumentsAreNonportable()
    {
        var schema = SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<ISchemaArrays>());
        var get = schema.Methods.Single(m => m.Name == nameof(ISchemaArrays.GetAsync));
        var bytes = schema.Methods.Single(m => m.Name == nameof(ISchemaArrays.BytesAsync));
        Check(!get.ResponseNullable && schema.Types[get.ResponseTypeIndex] is
        { Kind: SchemaTypeKind.Array, IsPortable: false }, "Default must remain a non-nullable CLR value.");
        Check(schema.Types[bytes.ResponseTypeIndex] is { Kind: SchemaTypeKind.Bytes, IsPortable: false } &&
              !schema.Types[bytes.RequestTypeIndex].IsPortable, "Immutable byte arrays need the same default marker in arguments.");
        Check(schema.Types.Single(t => t.Name == "int[]").IsPortable, "Ordinary arrays remain portable.");
    }

    [Test]
    public async Task ImmutableArrayDefaultsSurviveNativeDynamicAndEmitCalls()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var builder = Server().ReplaceService<ISchemaArrays>(new ArrayService())
            .EnableSchemaIntrospection(options =>
            {
                options.Authorize = static identity => identity.HasScope("schema.read");
                options.Allow<ISchemaArrays>();
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = Client(port);
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        Check((await client.GetProxy<ISchemaArrays>().GetAsync()).IsDefault, "The native result should be default.");
        var view = await SharpLinkDynamicClient.CreateAsync(client, nameof(ISchemaArrays), ct);
        Check(view.Schema.Methods.All(m => !m.ResponseNullable), "Default does not make a value type nullable.");
        const string marker = """{"$default":true}""";
        async Task<string> Invoke(string name, string arguments = "[]") =>
            Encoding.UTF8.GetString(await view.InvokeAsync(name, Encoding.UTF8.GetBytes(arguments), cancellationToken: ct));

        Check(await Invoke("GetAsync") == marker, "Default native array response.");
        Check(await Invoke("EchoAsync", "[" + marker + "]") == marker &&
              await Invoke("EchoAsync", "[[]]") == "[]" &&
              await Invoke("EchoAsync", """[["a",null]]""") == """["a",null]""", "Framed array states.");
        Check(await Invoke("BytesAsync", "[" + marker + "]") == marker &&
              await Invoke("BytesAsync", """[""]""") == "\"\"" &&
              await Invoke("BytesAsync", """["AQI="]""") == "\"AQI=\"", "Byte array states.");
        const string item = """{"Numbers":{"$default":true},"Labels":{"$default":true},"Bytes":{"$default":true},"Strict":[]}""";
        Check(await Invoke("CopyAsync", "[" + item + "]") == item, "Defaults must survive nested DTO fields.");
        await ExpectAsync(Invoke("EchoAsync", "[null]"), SharpLinkErrorCode.InvalidArgument, ct);

        var messages = new[] { marker, "[]", "[1,2]" };
        async IAsyncEnumerable<ReadOnlyMemory<byte>> Upload()
        {
            await Task.Yield();
            foreach (var message in messages) yield return Encoding.UTF8.GetBytes(message);
        }
        var streams = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> { ["items"] = Upload() };
        var received = new List<string>();
        await foreach (var result in view.InvokeDuplexStreamingAsync("RelayAsync", streams, cancellationToken: ct))
            received.Add(Encoding.UTF8.GetString(result));
        Check(messages.SequenceEqual(received), "Duplex traffic must distinguish default, empty and populated arrays.");

        using var emit = new SharpLinkEmitClient(view);
        int Args(string name) => view.Schema.Methods.Single(m => m.Name == name).RequestTypeIndex;
        Check(await emit.InvokeAsync("GetAsync", cancellationToken: ct) is null, "Emit default response.");
        foreach (var name in new[] { "EchoAsync", "BytesAsync" })
        {
            var request = emit.Create(Args(name), (object?)null);
            Check(await emit.InvokeAsync(name, request, cancellationToken: ct) is null, "Emit default round trip.");
        }
        Check(await emit.InvokeAsync("EchoAsync", emit.Create(Args("EchoAsync"), (object)Array.Empty<string>()),
            cancellationToken: ct) is string[] { Length: 0 }, "Emit empty is distinct from default.");
        Check(await emit.InvokeAsync("BytesAsync", emit.Create(Args("BytesAsync"), new byte[] { 1, 2 }),
            cancellationToken: ct) is byte[] bytes && bytes.AsSpan().SequenceEqual(new byte[] { 1, 2 }),
            "Emit preserves existing byte array inputs and results.");
        var envelope = view.Schema.Methods.Single(m => m.Name == "CopyAsync").ResponseTypeIndex;
        var dto = emit.Create(envelope, null, null, null, Array.Empty<int>());
        var copy = await emit.InvokeAsync("CopyAsync", emit.Create(Args("CopyAsync"), dto), cancellationToken: ct);
        Check(copy is ITuple fields && fields[0] is null && fields[1] is null && fields[2] is null &&
              fields[3] is int[] { Length: 0 }, "Emit DTO field defaults.");
        try { emit.Create(envelope, null, null, null, null); }
        catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.InvalidArgument) { return; }
        throw new InvalidOperationException("Emit must still reject null for the ordinary int[] field.");
    }

    [Test]
    public async Task EmitRequestItemHooksPreserveDefaultImmutableArraysAndRejectNullArrays()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "emit-arrays-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe)
            .AllowAnonymous("in").AllowDiscovery("in").Build();
        await using var registration = await server.CreateServiceAsync<ISchemaArrays>(new ArrayService(), Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("out", ct);
        var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(ISchemaArrays), ct);
        using var emit = new SharpLinkEmitClient(view);
        var seen = 0;
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.RequestMessages<object?>((item, _) =>
        {
            Interlocked.Increment(ref seen);
            return item;
        })], outbound: true, cancellationToken: ct);

        var inputs = new Dictionary<string, IAsyncEnumerable<object?>> { ["items"] = Items() };
        var results = new List<object?>();
        await foreach (var item in emit.InvokeDuplexStreamingAsync(nameof(ISchemaArrays.RelayAsync), inputs, cancellationToken: ct))
            results.Add(item);
        Check(seen == 3 && results.Count == 3 && results[0] is null && results[1] is int[] { Length: 0 } &&
            results[2] is int[] values && values is [42], "Interception changed an immutable array state.");

        inputs["items"] = Items();
        await using var reader = emit.InvokeDuplexStreamingAsync(nameof(ISchemaArrays.StrictRelayAsync), inputs,
            cancellationToken: ct).GetAsyncEnumerator(ct);
        await ExpectAsync(reader.MoveNextAsync().AsTask(), SharpLinkErrorCode.InvalidArgument, ct);
        Check(seen == 4, "The first null array must fail at the message hook.");

        static async IAsyncEnumerable<object?> Items()
        {
            await Task.Yield();
            yield return null;
            yield return Array.Empty<int>();
            yield return new[] { 42 };
        }
    }
}
