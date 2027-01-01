using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task AllV4OpcodesMatchIndependentLittleEndianHeaders()
    {
        // Vector bodies are independent of PeerFrame.Encode and cover both
        // request origins. The values below also pin the wire lane assignment.
        (byte Kind, byte Lane, byte Origin, long Id, string Body)[] vectors =
        [
            (0, 0, 0, 0, "0000030000000000000001000000000000000000100000004000010000000000"),
            (1, 0, 0, 0, "0000030000000000000001000000000000000000100000004000010000000000"),
            (2, 0, 1, 1, "0100000000000000000000000000000000000000000000000100000002000000000000000300000000000000"),
            (3, 1, 1, 1, "0000000000000000020000000000000003000000000000000100000100000000"),
            (4, 2, 0, 1, "0100000100000000809698000000000001000161016207000000"),
            (5, 1, 0, 1, "0900000003000000"),
            (6, 0, 0, 1, ""),
            (7, 3, 1, 1, "02000007000000"),
            (8, 3, 1, 1, "0200"),
            (9, 0, 1, 1, "0200"),
            (9, 0, 1, 1, "02000200"),
            (9, 0, 0, 1, "00001000"),
            (10, 0, 1, 0, "0100000000000000"),
            (11, 0, 1, 0, ""),
            (12, 0, 0, 0, "0100000100000000"),
            (13, 0, 0, 0, "0100000000000000"),
            (14, 0, 0, 1, "ABCD"),
            (15, 0, 0, 1, "ABCD"),
            (16, 0, 1, 0, "030000000000")
        ];
        foreach (var vector in vectors)
        {
            var body = Convert.FromHexString(vector.Body);
            var buffer = new ArrayBufferWriter<byte>();
            new PeerFrame((PeerOp)vector.Kind, vector.Origin, vector.Id, body).Write(buffer);
            var wire = buffer.WrittenMemory.ToArray();
            Check(wire[0] == 0x8B && wire[1] == vector.Kind && wire[2] == vector.Origin && wire[3] == vector.Lane &&
                BinaryPrimitives.ReadInt32LittleEndian(wire.AsSpan(4)) == body.Length &&
                BinaryPrimitives.ReadInt64LittleEndian(wire.AsSpan(8)) == vector.Id && wire.AsSpan(16).SequenceEqual(body),
                "Protocol v4 header assignment changed.");
            for (int i = 0; i <= wire.Length; ++i)
            {
                var pipe = new Pipe();
                await pipe.Writer.WriteAsync(wire.AsMemory(0, i));
                var read = PeerFrame.ReadAsync(pipe.Reader, 256, default);
                await pipe.Writer.WriteAsync(wire.AsMemory(i));
                var decoded = await read;
                Check((byte)decoded.Kind == vector.Kind && decoded.Id == vector.Id &&
                    decoded.Origin == vector.Origin && decoded.Body.SequenceEqual(body), "Frame fragmentation changed decoding.");
                await pipe.Writer.CompleteAsync();
                await pipe.Reader.CompleteAsync();
            }
        }
    }

    private sealed class ProbeHeaders : ISharpLinkInterceptor
    {
        internal SharpLinkMetadata? Headers;
        internal SharpLinkInvocationObservation? Observation;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Observation = next.Observe();
            return next.InvokeAsync(request, Headers);
        }
    }

    [Test]
    public async Task HealthProbeBitIsRequestOnlyAndPreservesAllMetadataSlots()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .Authenticate("wire", RolloutIdentity("tenant", "health")).Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var stage = new ProbeHeaders();
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around(stage)], outbound: true,
            cancellationToken: ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var add = contract.Methods.Single(m => m.Name == "Add");
        var route = 0x1000001 + contract.Methods.TakeWhile(m => m.Name != "Add").Count();
        var proxy = PeerChannel.Create<INodeV5Counter>(node, () => [peer], null,
            probe: new NodeHealthProbe(node.Clock, TimeSpan.FromSeconds(10))).Service;
        for (int id = 1; id <= 2; ++id)
        {
            int count = id == 1 ? 0 : 128;
            if (count != 0)
                stage.Headers = new SharpLinkMetadata(Enumerable.Repeat(new KeyValuePair<string, string>("a", "b"), count).ToArray());
            var pending = proxy.Add(41, ct).AsTask();
            if (id == 1) await wire.GrantAsync(0, 1, contract, 0x1000001);
            var request = await wire.ReadAsync(4, 0, id);
            Check(request.Long() == route && request.Long() is > 0 and <= 100_000_000 &&
                request.Short() == (0x8000 | count), "Incorrect probe request prefix.");
            for (int i = 0; i < count; ++i)
                Check(request.Int() == 0x62016101, "An interceptor header was changed.");
            request.End(I32(41));
            await wire.WriteAsync(5, 0, id, [.. new byte[6], 1, 0, 1, 97, 1, 98, .. I32(42)]);
            Check(await pending.WaitAsync(ct) == 42 && stage.Observation?.ResponseHeaders?[0].Value == "b",
                "The probe lost its response observation.");
        }

        // A scope alone cannot opt this service in. Only the high bit of
        // Request is defined, and the remaining count may never exceed 128.
        await wire.WriteAsync(2, 1, 1, WireView(contract.ContractId, add));
        (await wire.ReadAsync(3, 1, 1)).End([.. new byte[8], .. MethodBytes(add), .. I64(0x1000001)]);
        long next = 0;
        foreach (var field in new[] { 0x8000, 0x4000, 0x0081, 0x8081, 0xC000 })
        {
            await wire.WriteAsync(4, 1, ++next, [.. I64(0x1000001), .. I64(100_000_000),
                (byte)(field & 255), (byte)(field >> 8), .. I32(41)]);
            (await wire.ReadAsync(5, 1, next)).End([.. I32(field == 0x8000 ? 4 : 7), .. I32(0)]);
        }
        await ExpectAsync<SharpLinkException>(() => Task.FromResult(
            PeerFrame.ReadResult(new byte[] { 0, 0, 0, 0, 0, 0, 0, 128 }, out _)),
            e => e.Code == SharpLinkErrorCode.ProtocolViolation);
    }

    [Test]
    public async Task CreditCountsHaveOneCanonicalBoundedEncoding()
    {
        foreach (var count in new[] { 0, 1, 17, 256, 65535 })
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(Convert.FromHexString("8B0900000400000001000000000000000200"));
            await pipe.Writer.WriteAsync(new byte[] { (byte)count, (byte)(count >> 8) });
            await pipe.Writer.CompleteAsync();
            await ExpectAsync<SharpLinkException>(() => PeerFrame.ReadAsync(pipe.Reader, 256, default).AsTask(),
                ex => ex.Code == SharpLinkErrorCode.ProtocolViolation);
            await pipe.Reader.CompleteAsync();
        }
    }

    [Test]
    public async Task InvalidV4HeadersAreRejectedBeforeWaitingForAnyBody()
    {
        string[] headers =
        [
            "8A040002080000000100000000000000",
            "8BFF0002080000000100000000000000",
            "8B040202080000000100000000000000",
            "8B040000080000000100000000000000",
            "8B040002FFFFFFFF0100000000000000",
            "8B040002010100000100000000000000",
            "8B040002080000000000000000000000",
            "8B040002080000000000000000000080",
            "8B000000190000000000000000000000",
            "8B0200002B0000000100000000000000",
            "8B060000010000000100000000000000",
            "8B070003010000000100000000000000",
            "8B080003010000000100000000000000",
            "8B090000030000000100000000000000",
            "8B090000050000000100000000000000",
            "8B0A0100080000000100000000000000",
            "8B0B0100010000000000000000000000",
            "8B0C0100090000000000000000000000",
            "8B0D0100070000000000000000000000",
            "8B100000050000000000000000000000"
        ];
        foreach (var encoded in headers)
        {
            var pipe = new Pipe();
            await pipe.Writer.WriteAsync(Convert.FromHexString(encoded));
            await pipe.Writer.CompleteAsync();
            await ExpectAsync<SharpLinkException>(() => PeerFrame.ReadAsync(pipe.Reader, 256, default).AsTask(),
                ex => ex.Code == SharpLinkErrorCode.ProtocolViolation);
            await pipe.Reader.CompleteAsync();
        }
    }
}
