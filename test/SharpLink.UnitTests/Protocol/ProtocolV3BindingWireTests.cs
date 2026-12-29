using System.Buffers.Binary;

namespace SharpLink.UnitTests.Protocol;

public sealed class ProtocolV3BindingWireTests
{
    [Test]
    public void ReadOneReceiptAtATimeAcrossEverySplit()
    {
        var ack = CreateReceipt();
        var writer = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteAck(writer, ack);
        var firstLength = writer.WrittenCount;
        ContractBindingWire.WriteAck(writer, ack with
        {
            Contract = 99,
            Status = ContractBindStatus.Missing,
            BindingId = 0,
            Target = default,
            Routes = null
        });
        for (var at = 0; at <= writer.WrittenCount; at++)
        {
            var first = new Segment(writer.WrittenMemory[..at]);
            var second = first.Append(writer.WrittenMemory[at..]);
            var input = new ReadOnlySequence<byte>(first, 0, second, second.Memory.Length);
            var received = ContractBindingWire.ReadAck(ref input, 2);
            if (received.BindingId != ack.BindingId || received.Target != ack.Target ||
                received.Authority != ack.Authority || !received.Routes.AsSpan().SequenceEqual(ack.Routes.AsSpan()) ||
                input.Length != writer.WrittenCount - firstLength)
                throw new InvalidOperationException("Segmented v3 method routes failed to round-trip.");
            var last = ContractBindingWire.ReadAck(ref input, 0);
            if (!input.IsEmpty || last.Status != ContractBindStatus.Missing || last.Contract != 99 || last.Routes != null)
                throw new InvalidOperationException("BindAck reader crossed a receipt boundary.");
        }
    }

    [Test]
    public void RejectMalformedRoutesAndOversizedDeclarationsBeforePublication()
    {
        var writer = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteAck(writer, CreateReceipt());
        var encoded = writer.WrittenSpan.ToArray();
        for (var i = 0; i < encoded.Length; i++)
            ExpectInvalid(encoded.AsMemory(0, i));
        ExpectInvalid(encoded, maxRoutes: 1);
        var first = ContractBindingWire.AckBytes;
        var second = first + ContractBindingWire.MethodRouteBytes;
        var copy = encoded.AsSpan().ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(first - sizeof(int)), int.MaxValue);
        ExpectInvalid(copy);
        encoded.CopyTo(copy, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(copy.AsSpan(first + sizeof(long)), 1);
        ExpectInvalid(copy);
        encoded.CopyTo(copy, 0);
        encoded.AsSpan(first, sizeof(long)).CopyTo(copy.AsSpan(second));
        ExpectInvalid(copy);
        encoded.CopyTo(copy, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(copy.AsSpan(second + sizeof(long)), RpcRouteId.Pack(1, 99).RawValue);
        ExpectInvalid(copy);
    }

    [Test]
    public void LargerReceiptsRejectDuplicatesOfEarlyMethodAndSlotIdentities()
    {
        var routes = new RpcMethodRoute[6];
        for (var i = 0; i < routes.Length; i++)
            routes[i] = new(i + 1, RpcRouteId.Pack((uint)i + 1, 1));
        var writer = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteAck(writer, CreateReceipt() with { Routes = routes });
        var decoded = ContractBindingWire.ReadAck(new ReadOnlySequence<byte>(writer.WrittenMemory));
        if (!decoded.Routes.AsSpan().SequenceEqual(routes))
            throw new InvalidOperationException("The larger receipt lost a route.");

        var last = ContractBindingWire.AckBytes + (routes.Length - 1) * ContractBindingWire.MethodRouteBytes;
        var copy = writer.WrittenSpan.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(last), routes[0].MethodId);
        ExpectInvalid(copy, routes.Length);

        copy = writer.WrittenSpan.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(copy.AsSpan(last + sizeof(long)),
            RpcRouteId.Pack(routes[0].RouteId.SlotIndex, 2).RawValue);
        ExpectInvalid(copy, routes.Length);
    }

    [Test]
    public void InvalidationSlotsInDifferentWordsAreIndependent()
    {
        long[] tokens = [ContractBindingWire.BindingId(0, 1), ContractBindingWire.BindingId(64, 2),
            ContractBindingWire.BindingId(ContractBindingWire.BindingLimit - 1, 3)];
        var writer = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteInvalidated(writer, tokens);
        Span<long> decoded = stackalloc long[tokens.Length];
        if (ContractBindingWire.ReadInvalidated(new(writer.WrittenMemory), decoded) != tokens.Length ||
            !decoded.SequenceEqual(tokens))
            throw new InvalidOperationException("An invalidation crossed a binding slot boundary.");
    }

    private static ContractBindAck CreateReceipt() => new(
        ContractBindStatus.Bound, 17, new RpcHash128(23, 29), new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
        ContractBindingWire.BindingId(1, 3), new(Guid.NewGuid(), 4),
        [new(7, RpcRouteId.Pack(1, RpcRouteId.MaxGeneration)), new(-11, RpcRouteId.Pack(2, 5))]);

    private static void ExpectInvalid(ReadOnlyMemory<byte> invalid, int maxRoutes = 2)
    {
        var input = new ReadOnlySequence<byte>(invalid);
        try
        {
            _ = ContractBindingWire.ReadAck(ref input, maxRoutes);
            throw new InvalidOperationException("An invalid method route was accepted.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation)
        {
            if (input.Length != invalid.Length)
                throw new InvalidOperationException("A rejected receipt consumed input.");
        }
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> memory) => Memory = memory;
        internal Segment Append(ReadOnlyMemory<byte> memory)
        {
            var segment = new Segment(memory) { RunningIndex = Memory.Length };
            Next = segment;
            return segment;
        }
    }
}
