using System.Text;

namespace SharpLink.Runtime;

internal readonly record struct SchemaInventoryResult(
    SharpLinkErrorCode Status, SharpLinkSchemaEntry[] Entries, ReadOnlyMemory<byte> Document)
{
    internal static SchemaInventoryResult Failure(SharpLinkErrorCode status) => new(status, [], default);
}

// Schema reads share the existing inventory operation ordering and control transport.
// A schema query is 16 bytes. Its reply is 4 mod 8 bytes, disjoint from both
// legacy inventory reply shapes. The version tag is mandatory in both directions.
internal static partial class ContractBindingWire
{
    private const long SchemaTag = 0x01304D4843534C53;
    internal const int SchemaQueryBytes = 16;
    private const int SchemaHeaderBytes = 20;
    private const int SchemaEntryPrefix = 28;
    private const int MaxContractNameBytes = 1024;
    internal const int MaxSchemaBytes = 256 * 1024;
    internal const int MaxSchemaContracts = 512;
    internal const int MaxSchemaReplyBytes = SchemaHeaderBytes + MaxSchemaBytes + 2048;
    private static readonly UTF8Encoding SchemaEncoding = new(false, true);

    private static bool IsSchemaReplyLength(int size)
        => size is >= SchemaHeaderBytes and <= MaxSchemaReplyBytes && (size - SchemaHeaderBytes) % 8 == 0;

    internal static void WriteSchemaQuery(IBufferWriter<byte> writer, long contractId)
    {
        var span = writer.GetSpan(SchemaQueryBytes);
        BinaryPrimitives.WriteInt64LittleEndian(span, SchemaTag);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], contractId);
        writer.Advance(SchemaQueryBytes);
    }

    internal static long ReadSchemaQuery(ReadOnlySequence<byte> payload)
    {
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out long tag) || tag != SchemaTag ||
            !reader.TryReadLittleEndian(out long contractId) || !reader.End)
            throw Invalid("Invalid schema inventory query.");
        return contractId;
    }

    private static int AlignedSchemaLength(int length) => (length + 7) & ~7;

    // A Get reply aligns the combined entry and document, excluding its fixed header.
    internal static int GetSchemaDocumentCapacity(string contractName, int payloadCapacity)
    {
        if (payloadCapacity <= SchemaHeaderBytes) return 0;
        var nameBytes = SchemaEncoding.GetByteCount(contractName);
        if (nameBytes is <= 0 or > MaxContractNameBytes) return 0;
        var usable = (Math.Min(payloadCapacity, MaxSchemaReplyBytes) - SchemaHeaderBytes) & ~7;
        return Math.Clamp(usable - SchemaEntryPrefix - nameBytes, 0, MaxSchemaBytes);
    }

    internal static void WriteSchemaResult(IBufferWriter<byte> writer, SchemaInventoryResult result, int capacity)
    {
        var documentBytes = result.Document.Length;
        var contentSize = documentBytes;
        if (documentBytes > MaxSchemaBytes || result.Entries.Length > MaxSchemaContracts)
            contentSize = MaxSchemaReplyBytes;
        else
        {
            foreach (var entry in result.Entries)
            {
                var count = SchemaEncoding.GetByteCount(entry.ContractName);
                if (count is <= 0 or > MaxContractNameBytes)
                {
                    contentSize = MaxSchemaReplyBytes;
                    break;
                }
                contentSize += SchemaEntryPrefix + count;
            }
        }

        var total = SchemaHeaderBytes + AlignedSchemaLength(contentSize);
        if (total > Math.Min(capacity, MaxSchemaReplyBytes))
        {
            result = SchemaInventoryResult.Failure(SharpLinkErrorCode.ResourceExhausted);
            total = SchemaHeaderBytes;
        }

        var data = writer.GetSpan(total)[..total];
        BinaryPrimitives.WriteInt64LittleEndian(data, SchemaTag);
        BinaryPrimitives.WriteInt32LittleEndian(data[8..], (int)result.Status);
        BinaryPrimitives.WriteInt32LittleEndian(data[12..], result.Entries.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data[16..], result.Document.Length);
        var rest = data[SchemaHeaderBytes..];
        foreach (var entry in result.Entries)
        {
            WriteContract(rest, entry.ContractId, entry.AssemblyHash);
            var length = SchemaEncoding.GetBytes(entry.ContractName.AsSpan(), rest[SchemaEntryPrefix..]);
            BinaryPrimitives.WriteInt32LittleEndian(rest[24..], length);
            rest = rest[(SchemaEntryPrefix + length)..];
        }
        result.Document.Span.CopyTo(rest);
        rest[result.Document.Length..].Clear();
        writer.Advance(total);
    }

    // Expired operations no longer retain a contract or a response buffer.
    // The disjoint lengths still allow full wire validation on terminal input.
    internal static void ValidateLateInventoryReply(ReadOnlySequence<byte> payload, bool allowSchema)
    {
        if (allowSchema && IsSchemaReplyLength(checked((int)payload.Length)))
            _ = ReadSchemaResultCore(payload, null);
        else
            _ = ReadInventory(payload);
    }

    internal static SchemaInventoryResult ReadSchemaResult(ReadOnlySequence<byte> payload, long contractId)
        => ReadSchemaResultCore(payload, contractId);

    private static SchemaInventoryResult ReadSchemaResultCore(ReadOnlySequence<byte> payload, long? contractId)
    {
        if (payload.Length > MaxSchemaReplyBytes || !IsSchemaReplyLength((int)payload.Length))
            throw Invalid("Invalid schema inventory reply length.");
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out long tag) || tag != SchemaTag ||
            !reader.TryReadLittleEndian(out int status) || !reader.TryReadLittleEndian(out int count) ||
            !reader.TryReadLittleEndian(out int bytes))
            throw Invalid("Missing schema inventory reply header.");
        if (status != 0)
        {
            var error = (SharpLinkErrorCode)status;
            if (error is not (SharpLinkErrorCode.Unimplemented or SharpLinkErrorCode.AuthenticationRejected or
                SharpLinkErrorCode.AuthenticationExpired or SharpLinkErrorCode.AuthorizationDenied or
                SharpLinkErrorCode.NotFound or SharpLinkErrorCode.ResourceExhausted or SharpLinkErrorCode.Unavailable)
                || count != 0 || bytes != 0 || !reader.End)
                throw Invalid("Invalid schema inventory error.");
            return SchemaInventoryResult.Failure(error);
        }
        var list = contractId.HasValue ? contractId.Value == 0 : bytes == 0;
        if (count is < 0 or > MaxSchemaContracts || bytes is < 0 or > MaxSchemaBytes ||
            (list ? bytes != 0 : count != 1 || bytes == 0) ||
            reader.Remaining < count * (SchemaEntryPrefix + 1) + bytes)
            throw Invalid("Schema reply exceeds the requested shape or limits.");

        var entries = new SharpLinkSchemaEntry[count];
        Span<byte> prefix = stackalloc byte[SchemaEntryPrefix];
        Span<byte> name = stackalloc byte[MaxContractNameBytes];
        for (var index = 0; index < count; index++)
        {
            if (!reader.TryCopyTo(prefix))
                throw Invalid("Truncated schema entry.");
            reader.Advance(prefix.Length);
            var (id, hash) = ReadContract(prefix);
            var size = BinaryPrimitives.ReadInt32LittleEndian(prefix[24..]);
            if ((contractId.HasValue && contractId != 0 && id != contractId) || (index != 0 && id <= entries[index - 1].ContractId) ||
                size is <= 0 or > MaxContractNameBytes || !reader.TryCopyTo(name[..size]))
                throw Invalid("Invalid schema entry identity or name.");
            reader.Advance(size);
            try
            {
                var text = SchemaEncoding.GetString(name[..size]);
                if (string.IsNullOrWhiteSpace(text))
                    throw Invalid("Empty schema contract name.");
                entries[index] = new SharpLinkSchemaEntry(id, text, hash);
            }
            catch (DecoderFallbackException)
            {
                throw Invalid("Schema contract name is not UTF-8.");
            }
        }

        if (reader.Remaining < bytes || reader.Remaining - bytes > 7)
            throw Invalid("Incorrect schema document length.");
        var document = reader.UnreadSequence.Slice(0, bytes).ToArray();
        reader.Advance(bytes);
        while (reader.TryRead(out var padding))
            if (padding != 0)
                throw Invalid("Invalid schema reply padding.");
        if (document.Length > 0)
        {
            try { _ = SchemaEncoding.GetCharCount(document); }
            catch (DecoderFallbackException) { throw Invalid("Schema document is not UTF-8."); }
        }
        return new(default, entries, document);
    }
}
