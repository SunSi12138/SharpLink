namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface ICollectionNullabilityProbe : IService
{
    ValueTask<int> CountAsync(string[] values, CancellationToken cancellationToken);
    ValueTask<string?[]> EchoAsync(string?[] values, CancellationToken cancellationToken);
    ValueTask<string[]> InvalidResultAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<string[]> RelayAsync(IAsyncEnumerable<string[]> rows, CancellationToken cancellationToken);
}

[RpcSerializable]
public sealed class NullableRows
{
    [RpcMember(1)] public RowGroup<string?> Optional { get; set; } = new();
    [RpcMember(2)] public RowGroup<string> Required { get; set; } = new();
    [RpcMember(3)] public Dictionary<string, List<string>?> Nested { get; set; } = [];
    [RpcMember(4)] public Dictionary<string, List<string?>> Other { get; set; } = [];
}

public sealed class RowGroup<T>
{
    [RpcMember(1)] public T[] Values { get; set; } = [];
}

public sealed partial class NodeV5Tests
{
    private sealed class CollectionNullabilityProbe : ICollectionNullabilityProbe
    {
        public int Calls;
        public ValueTask<int> CountAsync(string[] values, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return new(values.Length);
        }

        public ValueTask<string?[]> EchoAsync(string?[] values, CancellationToken cancellationToken) => new(values);
        public ValueTask<string[]> InvalidResultAsync(CancellationToken cancellationToken) => new(new string[] { null! });

        public async IAsyncEnumerable<string[]> RelayAsync(IAsyncEnumerable<string[]> rows,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var row in rows.WithCancellation(cancellationToken))
                yield return row.Length == 0 ? [null!] : row;
        }
    }

    [Test]
    public async Task GeneratedRpcCollectionsHonorElementAnnotations()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var pipe = "nullable-" + Guid.NewGuid().ToString("N");
        var service = new CollectionNullabilityProbe();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<ICollectionNullabilityProbe>(service, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.ConnectAsync("hub", ct);
        var proxy = session.GetProxy<ICollectionNullabilityProbe>();
        Check(await proxy.EchoAsync([null, "ok"], ct) is [null, "ok"], "Lost a nullable item.");
        await ExpectAsync<SharpLinkException>(() => proxy.CountAsync([null!], ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.InvalidArgument);
        Check(service.Calls == 0, "Invalid array reached the service.");
        await ExpectAsync<SharpLinkException>(() => proxy.InvalidResultAsync(ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.Internal);
        await using var relay = proxy.RelayAsync(Rows([null!]), ct).GetAsyncEnumerator(ct);
        await ExpectAsync<SharpLinkException>(() => relay.MoveNextAsync().AsTask(),
            e => e.Code == SharpLinkErrorCode.InvalidArgument);
        await using var output = proxy.RelayAsync(Rows([]), ct).GetAsyncEnumerator(ct);
        await ExpectAsync<SharpLinkException>(() => output.MoveNextAsync().AsTask(),
            e => e.Code == SharpLinkErrorCode.Internal);
        Check(await proxy.CountAsync(["valid"], ct) == 1 && service.Calls == 1 && session.IsActive,
            "Element rejection affected a subsequent valid request.");

        static async IAsyncEnumerable<string[]> Rows(string[] row)
        {
            await Task.Yield();
            yield return row;
        }
    }

    [Test]
    public void GeneratedDtoReadsRejectInvalidElementsBeforeReturningThePayload()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        using var writer = new PooledByteBufferWriter();
        // A raw CLR codec has no use-site annotation. Use its bytes to simulate
        // a sender that permits null where the receiving DTO disallows it.
        Reject<DirectSpanCollections, DirectSpanDto?[]>(2, [null]);
        Reject<NullableRows, Dictionary<string, List<string?>?>>(3, new() { ["row"] = [null] });
        Reject<NullableRows, Dictionary<string, List<string?>?>>(4, new() { ["row"] = null });

        void Reject<TDto, TField>(uint field, TField value)
        {
            writer.Clear();
            RpcGeneratedCodecWire.WritePresence(writer, true);
            RpcGeneratedCodecWire.WriteFieldKey(writer, field, RpcGeneratedWireType.LengthDelimited);
            var length = RpcGeneratedCodecWire.BeginLength(writer);
            context.Codecs.GetCodec<TField>().Serialize(value, writer);
            RpcGeneratedCodecWire.EndLength(writer, length);
            RpcGeneratedCodecWire.WriteObjectEnd(writer);
            var codec = context.Codecs.GetCodec<TDto>();
            try { codec.Deserialize(new ReadOnlySequence<byte>(writer.WrittenMemory)); }
            catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.DataLoss) { return; }
            throw new InvalidOperationException($"Accepted a null element in {typeof(TDto)} field {field}.");
        }
    }

    [Test]
    public void GeneratedDtoCollectionsHonorEachNestedUseSite()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        using var writer = new PooledByteBufferWriter();
        var codec = context.Codecs.GetCodec<NullableRows>();
        var value = new NullableRows
        {
            Optional = new() { Values = [null] },
            Required = new() { Values = ["ok"] },
            Nested = new() { ["row"] = null },
            Other = new() { ["row"] = [null] }
        };
        codec.Serialize(value, writer);
        var result = codec.Deserialize(new ReadOnlySequence<byte>(writer.WrittenMemory))!;
        Check(result.Optional.Values is [null] && result.Required.Values is ["ok"] &&
              result.Nested["row"] is null && result.Other["row"] is [null], "Unexpected nested null round trip.");

        value.Required.Values = [null!];
        Reject();
        value.Required.Values = [];
        value.Nested["row"] = [null!];
        Reject();
        value.Nested["row"] = null;
        value.Other["row"] = null!;
        Reject();

        void Reject()
        {
            writer.Clear();
            try { codec.Serialize(value, writer); }
            catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.InvalidArgument) { return; }
            throw new InvalidOperationException("A null element was accepted at a required use site.");
        }
    }
}
