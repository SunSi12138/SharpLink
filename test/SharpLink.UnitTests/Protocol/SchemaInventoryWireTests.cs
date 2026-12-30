using System.Buffers.Binary;
using SharpLink.Server;

namespace SharpLink.UnitTests.Protocol;

public sealed class SchemaInventoryWireTests
{
    private static readonly SharpLinkSchemaEntry Entry = new(-3, "N.I", new RpcHash128(7, 11));

    private static byte[] Encode(SchemaInventoryResult result, int capacity = int.MaxValue)
    {
        var writer = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteSchemaResult(writer, result, capacity);
        return writer.WrittenSpan.ToArray();
    }

    private static void Invalid(Action read)
    {
        try { read(); }
        catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.ProtocolViolation) { return; }
        throw new InvalidOperationException("Expected a malformed inventory document to be rejected.");
    }

    [Test]
    public void InventoryReadsMustStayDisjointAndMatchTheIssuedContract()
    {
        var query = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteSchemaQuery(query, Entry.ContractId);
        var packet = new ReadOnlySequence<byte>(query.WrittenMemory);
        if (ContractBindingWire.ReadSchemaQuery(packet) != Entry.ContractId)
            throw new InvalidOperationException("Signed contract ID did not round-trip.");
        Invalid(() => ContractBindingWire.ReadInventoryQueryAuthority(packet));
        Invalid(() => ContractBindingWire.ReadSchemaQuery(packet.Slice(1)));

        var data = Encode(new(default, [Entry], "{}"u8.ToArray()));
        var reply = new ReadOnlySequence<byte>(data);
        ContractBindingWire.ValidateLength(ContractBindingWire.InventoryReply, data.Length);
        Invalid(() => ContractBindingWire.ReadInventory(reply));
        Invalid(() => ContractBindingWire.ReadSchemaResult(reply, 0));
        Invalid(() => ContractBindingWire.ReadSchemaResult(reply, 7));
        var decoded = ContractBindingWire.ReadSchemaResult(reply, Entry.ContractId);
        if (decoded.Entries[0] != Entry || !decoded.Document.Span.SequenceEqual("{}"u8))
            throw new InvalidOperationException("Schema reply lost the binding or body.");
        data[^1] = 1;
        Invalid(() => ContractBindingWire.ReadSchemaResult(reply, Entry.ContractId));
        data[^1] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), int.MaxValue);
        Invalid(() => ContractBindingWire.ReadSchemaResult(reply, Entry.ContractId));
        var duplicate = Encode(new(default, [Entry, Entry], default));
        Invalid(() => ContractBindingWire.ReadSchemaResult(new ReadOnlySequence<byte>(duplicate), 0));
        var invalidText = Encode(new(default, [Entry], new byte[] { 0xFF }));
        Invalid(() => ContractBindingWire.ReadSchemaResult(new ReadOnlySequence<byte>(invalidText), Entry.ContractId));
    }

    [Test]
    public void EnumDeclarationsRequireBilateralSupportWithoutChangingOrdinaryInventory()
    {
        var current = ProtocolV2ContractManifestNegotiation.CreateImplementedPolicy(8192, 2048, 4096, []);
        var legacy = ProtocolV2NegotiationPolicy.Create(ProtocolV3Constants.MinorVersion,
            ProtocolV2Capabilities.ContractManifest, 8192, 2048, 4096, []);
        Check(current, current, true);
        Check(legacy, current, false);
        Check(current, legacy, false);

        static void Check(ProtocolV2NegotiationPolicy client, ProtocolV2NegotiationPolicy server, bool expected)
        {
            var offer = ProtocolV2Negotiator.CreateClientOffer(client, ProtocolV2Capabilities.ContractManifest, default);
            var negotiated = ProtocolV2Negotiator.NegotiateServer(offer, server);
            var reply = ProtocolV2Negotiator.ValidateServerResponse(offer, negotiated.Response, client);
            if (reply.Capabilities != negotiated.Options.Capabilities ||
                (reply.Capabilities & ProtocolV2Capabilities.ContractManifest) == 0 ||
                ((reply.Capabilities & ProtocolV2Capabilities.SchemaEnumMembers) != 0) != expected)
                throw new InvalidOperationException("Unexpected schema capability intersection.");
        }
    }

    [Test]
    public void SingleSchemaBudgetIncludesUtf8NameBytesAndReplyAlignment()
    {
        var entry = Entry with { ContractName = "库存.服务" };
        for (var capacity = 1024; capacity < 1040; capacity++)
        {
            var budget = ContractBindingWire.GetSchemaDocumentCapacity(entry.ContractName, capacity);
            var fits = Encode(new(default, [entry], new byte[budget]), capacity);
            var exceeds = Encode(new(default, [entry], new byte[budget + 1]), capacity);
            var ok = ContractBindingWire.ReadSchemaResult(new ReadOnlySequence<byte>(fits), entry.ContractId);
            var denied = ContractBindingWire.ReadSchemaResult(new ReadOnlySequence<byte>(exceeds), entry.ContractId);
            if (ok.Status != default || ok.Document.Length != budget || fits.Length > capacity ||
                denied.Status != SharpLinkErrorCode.ResourceExhausted)
                throw new InvalidOperationException("Document capacity disagrees with the aligned wire encoder.");
        }
    }

    [Test]
    public void NegotiatedCapacityMustYieldAnExplicitFailureWithoutPartialData()
    {
        var bytes = Encode(new(default, [Entry], new byte[1024]), 1024);
        var error = ContractBindingWire.ReadSchemaResult(new ReadOnlySequence<byte>(bytes), Entry.ContractId);
        if (error.Status != SharpLinkErrorCode.ResourceExhausted || error.Entries.Length != 0 || !error.Document.IsEmpty)
            throw new InvalidOperationException("A bounded reply must not include a truncated document.");
    }

    [Test]
    public void PublicationRequiresBothAnExplicitPolicyAndAnAllowlist()
    {
        var builder = SharpLinkServerBuilder.Create();
        try
        {
            builder.EnableSchemaIntrospection(o => o.Allow(1));
            throw new Exception("Missing authorization was accepted.");
        }
        catch (InvalidOperationException) { }
        try
        {
            builder.EnableSchemaIntrospection(o => o.Authorize = static _ => true);
            throw new Exception("Missing allowlist was accepted.");
        }
        catch (InvalidOperationException) { }
        try
        {
            builder.EnableSchemaIntrospection(o =>
            {
                o.Allow(1);
                o.Authorize = static _ => true;
                o.MaxSchemaBytes = 256 * 1024 + 1;
            });
            throw new Exception("Oversized schema settings were accepted.");
        }
        catch (ArgumentOutOfRangeException) { }
    }
}
