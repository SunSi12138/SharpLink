using System.Text.Json;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public void RequiredDtoMemberCannotBeWrittenAsNull()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var codec = context.Codecs.GetCodec<DirectSpanDto>();
        var value = new DirectSpanDto { Text = null! };
        using var packet = new PooledByteBufferWriter();
        Reject(() => codec.Serialize(value, packet));
        Reject(() => codec.Serialize(value, new ArrayBufferWriter<byte>()));
        var sized = (IRpcSizedCodec<DirectSpanDto>)codec;
        Reject(() => sized.TryGetEncodedSize(value, out _));
        Reject(() => sized.TryGetEncodedSize(value, out _, out _));
        Check(packet.WrittenCount == 0, "Rejected a required string after advancing the writer.");

        static void Reject(Action write)
        {
            try { write(); }
            catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.InvalidArgument) { return; }
            throw new InvalidOperationException("A required non-null string was accepted.");
        }
    }
}

public sealed class ProjectedRow<T>
{
    [RpcMember(1)] public T Value { get; set; } = default!;
    [RpcMember(2), RpcRequired] public string Label { get; set; } = "";
    [RpcMember(3), RpcRequired] public string? Note { get; set; }
}

[RpcContract, SharpLinkDiscoverable]
public interface IDtoProjection : IService
{
    [NonCancellable] ValueTask<ProjectedRow<string?>> EchoAsync(ProjectedRow<string> strict, ProjectedRow<string?> optional);
    [NonCancellable] ValueTask<ProjectedRow<string>> InvalidAsync();
}

public sealed partial class SchemaDiscoveryTests
{
    private sealed class ProjectionService : IDtoProjection
    {
        public int Calls;
        public ValueTask<ProjectedRow<string?>> EchoAsync(ProjectedRow<string> strict, ProjectedRow<string?> optional)
        {
            Calls++;
            Check(strict.Value == "" && strict.Label == "ok" && strict.Note is null, "Unexpected strict row.");
            return new(optional);
        }

        public ValueTask<ProjectedRow<string>> InvalidAsync() => new(new ProjectedRow<string>());
    }

    [Test]
    public async Task StaticAndDynamicDtoCallsCheckTheSameClosedMemberProjection()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var service = new ProjectionService();
        var builder = Server().ReplaceService<IDtoProjection>(service)
            .EnableSchemaIntrospection(options =>
            {
                options.Authorize = static identity => identity.HasScope("schema.read");
                options.Allow<IDtoProjection>();
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = Client(port);
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var proxy = await client.PrepareTestServiceAsync<IDtoProjection>();
        var view = await SharpLinkDynamicClient.CreateAsync(client, nameof(IDtoProjection), ct);
        using var emit = new SharpLinkEmitClient(view);
        var request = view.Schema.Methods.Single(m => m.Name == "EchoAsync").RequestTypeIndex;
        var args = view.Schema.Types[request].Fields!;
        const string valid = """[{"Value":"","Label":"ok","Note":null},{"Value":null,"Label":"","Note":"ok"}]""";
        var strict = new ProjectedRow<string> { Label = "ok" };
        var optional = new ProjectedRow<string?> { Note = "ok" };
        await ExpectAsync(InvokeStatic(), SharpLinkErrorCode.InvalidArgument, ct);
        strict.Value = "";
        strict.Label = null!;
        await ExpectAsync(InvokeStatic(), SharpLinkErrorCode.InvalidArgument, ct);
        strict.Label = "ok";
        var invalid = """[{"Value":null,"Label":"ok","Note":null},{"Value":null,"Label":"","Note":"ok"}]"""u8.ToArray();
        await ExpectAsync(view.InvokeAsync("EchoAsync", invalid, cancellationToken: ct).AsTask(),
            SharpLinkErrorCode.InvalidArgument, ct);
        try
        {
            _ = emit.Create(args[0].TypeIndex, null, "ok", null);
            throw new InvalidOperationException("Emit accepted a null non-nullable field.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.InvalidArgument) { }
        Check(service.Calls == 0, "Invalid request reached the service.");
        await ExpectAsync(proxy.InvalidAsync().AsTask(), SharpLinkErrorCode.Internal, ct);
        await ExpectAsync(view.InvokeAsync("InvalidAsync", cancellationToken: ct).AsTask(), SharpLinkErrorCode.Internal, ct);
        await ExpectAsync(emit.InvokeAsync("InvalidAsync", cancellationToken: ct).AsTask(), SharpLinkErrorCode.Internal, ct);

        Check(await proxy.EchoAsync(strict, optional) is { Value: null, Label: "", Note: "ok" }, "Static mismatch.");
        using var json = JsonDocument.Parse(await view.InvokeAsync("EchoAsync",
            System.Text.Encoding.UTF8.GetBytes(valid), cancellationToken: ct));
        Check(json.RootElement.GetProperty("Value").ValueKind == JsonValueKind.Null &&
            json.RootElement.GetProperty("Note").GetString() == "ok", "Interpreter mismatch.");
        var input = emit.Create(request, emit.Create(args[0].TypeIndex, "", "ok", null),
            emit.Create(args[1].TypeIndex, null, "", "ok"));
        Check(await emit.InvokeAsync("EchoAsync", input, cancellationToken: ct) is ITuple tuple &&
            tuple[0] is null && tuple[1] is "" && tuple[2] is "ok" && service.Calls == 3, "Emit mismatch.");

        async Task InvokeStatic() => await proxy.EchoAsync(strict, optional);
    }
}

[RpcSerializable]
public sealed class ProjectedRows
{
    [RpcMember(1)] public ProjectedRow<string>[] Rows { get; set; } = [];
}

public sealed partial class NodeV5Tests
{
    [Test]
    public void BoundDtoFieldsDistinguishMissingAndNullAcrossSegments()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var raw = context.Codecs.GetCodec<ProjectedRow<string>>();
        var parent = context.Codecs.GetCodec<ProjectedRows>();
        byte[] explicitNull = [1, 8, 22, 0, 0, 0, 0, 24, 0];
        Check(raw.Deserialize(new ReadOnlySequence<byte>(explicitNull)) is { Value: null },
            "An unbound CLR codec must not pick a use-site policy.");
        Verify(explicitNull, false);
        Verify([1, 22, 0, 0, 0, 0, 24, 0], true); // Missing optional value
        Verify([1, 14, 0, 0, 0, 0, 22, 0, 0, 0, 0, 0], false); // Missing required nullable note
        Verify([1, 14, 0, 0, 0, 0, 16, 24, 0], false); // Null required label

        void Verify(byte[] item, bool valid)
        {
            byte[] bytes = [1, 14, (byte)(5 + item.Length), 0, 0, 0, 2, (byte)item.Length, 0, 0, 0, .. item, 0];
            for (var split = 0; split < bytes.Length; split++)
            {
                var first = new ProjectionSegment(bytes.AsMemory(0, split));
                var last = first.Append(bytes.AsMemory(split));
                var input = split == 0 ? new ReadOnlySequence<byte>(bytes) :
                    new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
                try
                {
                    Check(parent.Deserialize(input) is { Rows: [{ Value: null, Label: "", Note: null }] } && valid,
                        $"Invalid projected row at split {split}.");
                }
                catch (SharpLinkException error) when (!valid && error.Code == SharpLinkErrorCode.DataLoss) { }
            }
        }
    }

    private sealed class ProjectionSegment : ReadOnlySequenceSegment<byte>
    {
        internal ProjectionSegment(ReadOnlyMemory<byte> memory) => Memory = memory;
        internal ProjectionSegment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new ProjectionSegment(memory) { RunningIndex = Memory.Length };
            Next = next;
            return next;
        }
    }
}
