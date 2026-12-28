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
