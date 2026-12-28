namespace SharpLink.UnitTests.Protocol;

public sealed class ProtocolV3HandshakeBindingTests
{
    private static readonly ContractBind SContract = new(42, new RpcHash128(2, 3), default);
    private static readonly HandshakeBinding SRequired = new(SContract, [new(101, 201), new(102, 202)], true);

    [Test]
    public void AFragmentedOfferShouldKeepCredentialsPeerSummaryAndSignaturesSeparate()
    {
        var options = new SharpLinkProtocolOptions { MaxHandshakeBindEntries = 2, MaxMetadataBytes = 2 };
        var writer = new ArrayBufferWriter<byte>();
        var request = new ProtocolV2HandshakeRequest(ProtocolV3Constants.MinorVersion,
            ProtocolV2Capabilities.PeerBidirectionalRpc, ProtocolV2Capabilities.None,
            options.MaxFramePayloadBytes, 1024, 4096, new byte[] { 22, 23 },
            ResponseCompressionPreferenceGeneration: 42, AllowResponseCompression: false);
        ProtocolV2PayloadCodec.WriteHandshakeRequest(writer, request, options);
        var offer = new HandshakeOffer(new[] { SRequired }, new[] { SContract });
        offer.Write(writer, options.MaxHandshakeBindEntries);
        var payload = writer.WrittenMemory;
        for (var split = 1; split < payload.Length; split++)
        {
            var first = new Segment(payload[..split]);
            var last = first.Append(payload[split..]);
            var sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
            var result = ProtocolV2PayloadCodec.ReadHandshakeRequest(sequence, options, out var decoded);
            Ensure(result.AuthenticationPayload.Span.SequenceEqual(request.AuthenticationPayload.Span) &&
                !result.AllowResponseCompression && result.ResponseCompressionPreferenceGeneration == 42);
            Ensure(decoded.Exposed.Length == 1 && decoded.Exposed.Span[0] == SContract);
            Ensure(decoded.Desired.Length == 1 && decoded.Desired.Span[0].Required &&
                decoded.Desired.Span[0].Methods.AsSpan().SequenceEqual(SRequired.Methods));
        }
        options.MaxHandshakeBindEntries = 1;
        ExpectViolation(() => ProtocolV2PayloadCodec.ReadHandshakeRequest(new(payload), options));
    }

    [Test]
    public void ContractAndMethodBudgetsShouldBeIndependentAndCheckedBeforeAllocation()
    {
        var writer = new ArrayBufferWriter<byte>();
        new HandshakeOffer(new[] { SRequired }, default).Write(writer, 2);
        var bytes = writer.WrittenMemory;
        ExpectViolation(() => HandshakeOffer.Read(new(bytes), 1));
        for (var cut = 1; cut < bytes.Length; cut++)
            ExpectViolation(() => HandshakeOffer.Read(new(bytes[..cut]), 2));
        var invalidFlag = bytes.ToArray();
        invalidFlag[HandshakeOffer.PrefixBytes + ContractBindingWire.BindBytes] = 2;
        ExpectViolation(() => HandshakeOffer.Read(new(invalidFlag), 2));
        var duplicateMethod = SRequired with { Methods = [new(101, 201), new(101, 202)] };
        writer.Clear();
        new HandshakeOffer(new[] { duplicateMethod }, default).Write(writer, 2);
        ExpectViolation(() => HandshakeOffer.Read(new(writer.WrittenMemory), 2));
        writer.Clear();
        new HandshakeOffer(new[] { SRequired, SRequired }, default).Write(writer, 4);
        ExpectViolation(() => HandshakeOffer.Read(new(writer.WrittenMemory), 4));
    }

    [Test]
    public void RouteRepliesShouldRejectMissingMethodsAliasedSlotsAndMixedAuthorities()
    {
        var ack = new ContractBindAck(ContractBindStatus.Bound, SContract.Contract, SContract.Hash,
            new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), ContractBindingWire.BindingId(0, 1),
            new(Guid.NewGuid(), 1), [new(101, RpcRouteId.Pack(1, 1)), new(102, RpcRouteId.Pack(2, 1))]);
        var writer = new ArrayBufferWriter<byte>();
        HandshakeOffer.WriteResults(writer, [ack]);
        var payload = new ReadOnlySequence<byte>(writer.WrittenMemory);
        SRequired.Verify(HandshakeOffer.ReadResults(payload, 2)[0]);
        ExpectViolation(() => HandshakeOffer.ReadResults(payload, 1));
        ExpectViolation(() => HandshakeOffer.ReadResults(payload.Slice(0, payload.Length - 1), 2));
        ExpectViolation(() => SRequired.Verify(ack with { Routes = [new(102, RpcRouteId.Pack(1, 1))] }));
        var single = SRequired with { Methods = [new(101, 201)] };
        ExpectViolation(() => single.Verify(ack));
        var other = ack with { Contract = 99, BindingId = ContractBindingWire.BindingId(1, 1) };
        writer.Clear();
        HandshakeOffer.WriteResults(writer, [ack, other]);
        ExpectViolation(() => HandshakeOffer.ReadResults(new(writer.WrittenMemory), 4));
        writer.Clear();
        other = other with
        {
            Authority = other.Authority with { PhysicalSession = Guid.NewGuid() },
            Routes = [new(99, RpcRouteId.Pack(3, 1))]
        };
        HandshakeOffer.WriteResults(writer, [ack, other]);
        ExpectViolation(() => HandshakeOffer.ReadResults(new(writer.WrittenMemory), 4));
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        internal Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    private static void Ensure(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Handshake extension did not round trip.");
    }

    private static void ExpectViolation(Action action)
    {
        try { action(); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation) { return; }
        throw new InvalidOperationException("Malformed handshake was accepted.");
    }
}
