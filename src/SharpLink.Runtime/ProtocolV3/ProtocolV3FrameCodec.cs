using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpLink.Runtime;

/// <summary>Writes naturally aligned 16-byte Protocol v3 frames (RFC-001).</summary>
internal static class ProtocolV3FrameWriter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteHeader(
        IBufferWriter<byte> writer,
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        RpcFramePriority priority,
        int payloadLength,
        ulong requestId)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (payloadLength < 0)
            throw new ArgumentOutOfRangeException(nameof(payloadLength));
        var priorityBits = (byte)priority;
        if (priorityBits > (byte)RpcFramePriority.BulkStream)
            throw new ArgumentOutOfRangeException(nameof(priority));

        WriteHeader(writer.GetSpan(ProtocolV3Constants.HeaderBytes), type, flags, priority, payloadLength, requestId);
        writer.Advance(ProtocolV3Constants.HeaderBytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteHeader(Span<byte> span, ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags, RpcFramePriority priority, int payloadLength, ulong requestId)
    {
        span[0] = ProtocolV3Constants.Magic;
        span[1] = (byte)type;
        span[2] = (byte)flags;
        span[3] = (byte)priority;
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], payloadLength);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..16], requestId);
    }

    /// <summary>
    /// Writes a Protocol v3 Request frame with an 8-byte generational <see cref="RpcRouteId"/> prefix
    /// (24-byte naturally aligned header+route prefix).
    /// </summary>
    internal static void WriteRequestFrame(
        IBufferWriter<byte> writer,
        ulong requestId,
        RpcRouteId routeId,
        ReadOnlySpan<byte> body,
        ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.HasReturn,
        RpcFramePriority priority = RpcFramePriority.Request,
        long? timeBudgetTicks = null,
        SharpLinkMetadata? metadata = null,
        int maxMetadataBytes = 16 * 1024)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (requestId == 0)
            throw new ArgumentOutOfRangeException(nameof(requestId));
        if (!routeId.IsValid)
            throw new ArgumentOutOfRangeException(nameof(routeId));

        var effectiveFlags = flags & ~(ProtocolV2FrameFlags.HasTimeBudget | ProtocolV2FrameFlags.HasMetadata);
        var payloadLength = checked(ProtocolV3Constants.RequestPrefixBytes + body.Length);
        if (timeBudgetTicks.HasValue)
        {
            effectiveFlags |= ProtocolV2FrameFlags.HasTimeBudget;
            payloadLength = checked(payloadLength + sizeof(long));
        }

        var metadataLength = 0;
        if (metadata is { Count: > 0 })
        {
            metadataLength = ProtocolV2PayloadCodec.GetMetadataPayloadLength(metadata);
            if (metadataLength > maxMetadataBytes)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.ResourceExhausted,
                    $"Request metadata length {metadataLength} exceeds maximum {maxMetadataBytes} bytes.");
            }
            effectiveFlags |= ProtocolV2FrameFlags.HasMetadata;
            payloadLength = checked(payloadLength + sizeof(int) + metadataLength);
        }

        WriteHeader(writer, ProtocolV2FrameType.Request, effectiveFlags, priority, payloadLength, requestId);

        var prefixSpan = writer.GetSpan(ProtocolV3Constants.RequestPrefixBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(prefixSpan, routeId.RawValue);
        writer.Advance(ProtocolV3Constants.RequestPrefixBytes);

        if (timeBudgetTicks.HasValue)
        {
            var budgetSpan = writer.GetSpan(sizeof(long));
            BinaryPrimitives.WriteInt64LittleEndian(budgetSpan, timeBudgetTicks.Value);
            writer.Advance(sizeof(long));
        }

        if (metadataLength > 0)
        {
            var lenSpan = writer.GetSpan(sizeof(int));
            BinaryPrimitives.WriteInt32LittleEndian(lenSpan, metadataLength);
            writer.Advance(sizeof(int));
            ProtocolV2PayloadCodec.WriteMetadata(writer, metadata!);
        }

        if (!body.IsEmpty)
        {
            var bodySpan = writer.GetSpan(body.Length);
            body.CopyTo(bodySpan);
            writer.Advance(body.Length);
        }
    }

    /// <summary>
    /// Writes a Protocol v3 Response frame with zero-tax optional response metadata
    /// (0 extra bytes and 0 allocations when <paramref name="responseMetadata"/> is null or empty).
    /// </summary>
    internal static void WriteResponseFrame(
        IBufferWriter<byte> writer,
        ulong requestId,
        ReadOnlySpan<byte> body,
        ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.None,
        RpcFramePriority priority = RpcFramePriority.UnaryResponse,
        SharpLinkMetadata? responseMetadata = null,
        int maxMetadataBytes = 16 * 1024)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (requestId == 0)
            throw new ArgumentOutOfRangeException(nameof(requestId));

        var effectiveFlags = flags & ~ProtocolV2FrameFlags.HasMetadata;
        var payloadLength = body.Length;
        var metadataLength = 0;
        if (responseMetadata is { Count: > 0 })
        {
            metadataLength = ProtocolV2PayloadCodec.GetMetadataPayloadLength(responseMetadata);
            if (metadataLength > maxMetadataBytes)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.ResourceExhausted,
                    $"Response metadata length {metadataLength} exceeds maximum {maxMetadataBytes} bytes.");
            }
            effectiveFlags |= ProtocolV2FrameFlags.HasMetadata;
            payloadLength = checked(payloadLength + sizeof(int) + metadataLength);
        }

        WriteHeader(writer, ProtocolV2FrameType.Response, effectiveFlags, priority, payloadLength, requestId);

        if (metadataLength > 0)
        {
            var lenSpan = writer.GetSpan(sizeof(int));
            BinaryPrimitives.WriteInt32LittleEndian(lenSpan, metadataLength);
            writer.Advance(sizeof(int));
            ProtocolV2PayloadCodec.WriteMetadata(writer, responseMetadata!);
        }

        if (!body.IsEmpty)
        {
            var bodySpan = writer.GetSpan(body.Length);
            body.CopyTo(bodySpan);
            writer.Advance(body.Length);
        }
    }

    /// <summary>
    /// Writes a Protocol v3 StreamComplete frame on the <see cref="RpcFramePriority.BulkStream"/> lane
    /// (preserving the Exp 2 same-lane FIFO invariant) with optional completion trailers.
    /// </summary>
    internal static void WriteStreamCompleteFrame(
        IBufferWriter<byte> writer,
        ulong requestId,
        ushort streamId,
        SharpLinkMetadata? trailers = null,
        int maxMetadataBytes = 16 * 1024)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (requestId == 0)
            throw new ArgumentOutOfRangeException(nameof(requestId));

        var flags = ProtocolV2FrameFlags.None;
        var payloadLength = sizeof(ushort);
        var metadataLength = 0;
        if (trailers is { Count: > 0 })
        {
            metadataLength = ProtocolV2PayloadCodec.GetMetadataPayloadLength(trailers);
            if (metadataLength > maxMetadataBytes)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.ResourceExhausted,
                    $"Stream trailer metadata length {metadataLength} exceeds maximum {maxMetadataBytes} bytes.");
            }
            flags |= ProtocolV2FrameFlags.HasMetadata;
            payloadLength = checked(payloadLength + sizeof(int) + metadataLength);
        }

        WriteHeader(
            writer,
            ProtocolV2FrameType.StreamComplete,
            flags,
            RpcFramePriority.BulkStream,
            payloadLength,
            requestId);

        var streamSpan = writer.GetSpan(sizeof(ushort));
        BinaryPrimitives.WriteUInt16LittleEndian(streamSpan, streamId);
        writer.Advance(sizeof(ushort));

        if (metadataLength > 0)
        {
            var lenSpan = writer.GetSpan(sizeof(int));
            BinaryPrimitives.WriteInt32LittleEndian(lenSpan, metadataLength);
            writer.Advance(sizeof(int));
            ProtocolV2PayloadCodec.WriteMetadata(writer, trailers!);
        }
    }
}

/// <summary>Parses bounded 16-byte Protocol v3 frames and optional response metadata.</summary>
internal static class ProtocolV3FrameParser
{
    internal static bool TryReadFrame(
        ref ReadOnlySequence<byte> buffer,
        SharpLinkProtocolOptions limits,
        out ProtocolV3FrameHeader header,
        out ReadOnlySequence<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(limits);
        header = default;
        payload = default;

        if (!TryReadHeader(buffer, out var parsed, out var payloadLength))
            return false;
        var available = buffer.Length - ProtocolV3Constants.HeaderBytes;
        if (payloadLength < 0 || payloadLength > limits.MaxFramePayloadBytes)
        {
            throw ProtocolV2FrameParser.Violation(
                $"Protocol v3 frame payload length {payloadLength} is outside [0, {limits.MaxFramePayloadBytes}].");
        }

        if (available < payloadLength)
            return false;

        payload = buffer.Slice(ProtocolV3Constants.HeaderBytes, payloadLength);
        header = parsed;
        buffer = buffer.IsSingleSegment
            ? buffer.Slice(ProtocolV3Constants.HeaderBytes + payloadLength)
            : buffer.Slice(payload.End);
        return true;
    }

    private static SharpLinkException IncompatibleVersion() => new(SharpLinkErrorCode.Unimplemented,
        "Peer sent Protocol v2 (0x89). Protocol v3 (0x8A) is required.");

    internal static bool TryReadHeader(ReadOnlySequence<byte> buffer, out ProtocolV3FrameHeader header,
        out int payloadLength)
    {
        var available = buffer.Length - ProtocolV3Constants.HeaderBytes;
        if (available < 0)
        {
            var partial = new SequenceReader<byte>(buffer);
            if (partial.TryPeek(out var lead) && lead == ProtocolV2Constants.Magic)
                throw IncompatibleVersion();
            header = default;
            payloadLength = 0;
            return false;
        }

        byte magic, typeRaw, flagsRaw, priorityRaw;
        payloadLength = 0;
        header = default;
        ulong requestId;
        var first = buffer.FirstSpan;
        if (first.Length >= ProtocolV3Constants.HeaderBytes)
        {
            magic = first[0];
            typeRaw = first[1];
            flagsRaw = first[2];
            priorityRaw = first[3];
            payloadLength = BinaryPrimitives.ReadInt32LittleEndian(first[4..8]);
            requestId = BinaryPrimitives.ReadUInt64LittleEndian(first[8..16]);
        }
        else
        {
            var reader = new SequenceReader<byte>(buffer);
            if (!reader.TryRead(out magic) ||
                !reader.TryRead(out typeRaw) ||
                !reader.TryRead(out flagsRaw) ||
                !reader.TryRead(out priorityRaw) ||
                !reader.TryReadLittleEndian(out payloadLength) ||
                !reader.TryReadLittleEndian(out long requestIdBits))
            {
                return false;
            }
            requestId = unchecked((ulong)requestIdBits);
        }

        if (magic != ProtocolV3Constants.Magic)
        {
            if (magic == ProtocolV2Constants.Magic)
                throw IncompatibleVersion();
            throw ProtocolV2FrameParser.Violation(
                ProtocolViolationReason.InvalidMagic,
                $"Invalid Protocol v3 frame magic 0x{magic:X2}; expected 0x{ProtocolV3Constants.Magic:X2}, remaining={buffer.Length}.");
        }

        if ((priorityRaw & ~0x03) != 0)
        {
            throw ProtocolV2FrameParser.Violation(
                $"Protocol v3 header reserved priority bits must be zero; observed 0x{priorityRaw:X2}.");
        }

        header = new ProtocolV3FrameHeader(
            (ProtocolV2FrameType)typeRaw,
            (ProtocolV2FrameFlags)flagsRaw,
            (RpcFramePriority)priorityRaw,
            requestId);

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryReadRouteId(ref ReadOnlySequence<byte> payload, out RpcRouteId routeId)
    {
        if (payload.Length < ProtocolV3Constants.RequestPrefixBytes)
        {
            routeId = default;
            return false;
        }

        ulong raw;
        if (payload.FirstSpan.Length >= ProtocolV3Constants.RequestPrefixBytes)
        {
            raw = BinaryPrimitives.ReadUInt64LittleEndian(payload.FirstSpan);
        }
        else
        {
            Span<byte> scratch = stackalloc byte[ProtocolV3Constants.RequestPrefixBytes];
            payload.Slice(0, ProtocolV3Constants.RequestPrefixBytes).CopyTo(scratch);
            raw = BinaryPrimitives.ReadUInt64LittleEndian(scratch);
        }

        routeId = RpcRouteId.FromRaw(raw);
        payload = payload.Slice(ProtocolV3Constants.RequestPrefixBytes);
        return routeId.IsValid;
    }

    /// <summary>
    /// Reads optional metadata prefixed by a 4-byte length when <see cref="ProtocolV2FrameFlags.HasMetadata"/>
    /// is set; performs zero work and zero allocations when the flag is absent.
    /// </summary>
    internal static SharpLinkMetadata? ReadOptionalMetadata(
        ref ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        int maxMetadataBytes)
    {
        if ((flags & ProtocolV2FrameFlags.HasMetadata) == 0)
            return null;

        if (payload.Length < sizeof(int))
            throw ProtocolV2FrameParser.Violation("Metadata length prefix is truncated.");

        int metadataLength;
        if (payload.FirstSpan.Length >= sizeof(int))
        {
            metadataLength = BinaryPrimitives.ReadInt32LittleEndian(payload.FirstSpan);
        }
        else
        {
            Span<byte> scratch = stackalloc byte[sizeof(int)];
            payload.Slice(0, sizeof(int)).CopyTo(scratch);
            metadataLength = BinaryPrimitives.ReadInt32LittleEndian(scratch);
        }

        if (metadataLength < 0 || metadataLength > maxMetadataBytes)
        {
            throw ProtocolV2FrameParser.Violation(
                $"Frame metadata length {metadataLength} exceeds maximum {maxMetadataBytes} bytes.");
        }

        if (payload.Length - sizeof(int) < metadataLength)
            throw ProtocolV2FrameParser.Violation("Frame metadata payload is truncated.");

        var metadataSlice = payload.Slice(sizeof(int), metadataLength);
        payload = payload.Slice(sizeof(int) + metadataLength);
        return ProtocolV2PayloadCodec.ReadMetadata(metadataSlice);
    }
}
