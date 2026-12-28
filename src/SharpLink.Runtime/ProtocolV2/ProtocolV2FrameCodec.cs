using System.Diagnostics;

namespace SharpLink.Runtime;

/// <summary>Parses bounded SharpLink Protocol v3 frames.</summary>
internal static class ProtocolV2FrameParser
{
    private const ProtocolV2FrameFlags KnownFlags =
        ProtocolV2FrameFlags.Error |
        ProtocolV2FrameFlags.Truncated |
        ProtocolV2FrameFlags.HasTimeBudget |
        ProtocolV2FrameFlags.HasMetadata |
        ProtocolV2FrameFlags.Compressed |
        ProtocolV2FrameFlags.Cancellable |
        ProtocolV2FrameFlags.OneWay |
        ProtocolV2FrameFlags.HasReturn;

    /// <summary>Attempts to consume one complete frame from a sequence.</summary>
    internal static bool TryReadFrame(
        ref ReadOnlySequence<byte> buffer,
        SharpLinkProtocolOptions limits,
        out ProtocolV2FrameHeader header,
        out ReadOnlySequence<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return TryReadFrameCore(
            ref buffer,
            limits,
            limits.MaxFramePayloadBytes,
            negotiatedLimit: false,
            out header,
            out payload);
    }

    internal static bool TryReadFrame(
        ref ReadOnlySequence<byte> buffer,
        SharpLinkProtocolOptions limits,
        int maxFramePayloadBytes,
        out ProtocolV2FrameHeader header,
        out ReadOnlySequence<byte> payload)
        => TryReadFrameCore(
            ref buffer,
            limits,
            maxFramePayloadBytes,
            negotiatedLimit: true,
            out header,
            out payload);

    private static bool TryReadFrameCore(
        ref ReadOnlySequence<byte> buffer,
        SharpLinkProtocolOptions limits,
        int maxFramePayloadBytes,
        bool negotiatedLimit,
        out ProtocolV2FrameHeader header,
        out ReadOnlySequence<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(limits);
        Debug.Assert(maxFramePayloadBytes > 0);
        Debug.Assert(maxFramePayloadBytes <= limits.MaxFramePayloadBytes);
        header = default;
        payload = default;
        if (!ProtocolV3FrameParser.TryReadHeader(buffer, out var wire, out var payloadLength))
            return false;
        var available = buffer.Length - ProtocolV3Constants.HeaderBytes;
        if (payloadLength < 0)
            throw Violation("Frame payload length cannot be negative.");
        if (payloadLength > maxFramePayloadBytes)
        {
            var limitKind = negotiatedLimit ? "negotiated" : "configured";
            throw Violation(
                $"Frame payload length {payloadLength} exceeds the {limitKind} maximum of {maxFramePayloadBytes} bytes.");
        }

        var type = wire.Type;
        var flags = wire.Flags;
        var requestId = wire.RequestId;
        if (requestId != 0 && IsPlainDataFrame(type, flags, payloadLength))
        {
            if (available < payloadLength)
                return false;
            payload = buffer.Slice(ProtocolV3Constants.HeaderBytes, payloadLength);
        }
        else
        {
            // Header errors precede a short read. Payload shape errors must wait
            // for the declared bytes, even for a malformed fixed-length prefix.
            type = ParseType((byte)type);
            flags = ParseFlags((byte)flags);
            ValidateHeader(type, flags, requestId);
            if (ContractBindingWire.IsBindingFrame(type))
                ContractBindingWire.ValidateLength(type, payloadLength);
            if (available < payloadLength)
                return false;

            payload = buffer.Slice(ProtocolV3Constants.HeaderBytes, payloadLength);
            ValidatePayloadShape(type, flags, payload, limits);
        }

        header = new ProtocolV2FrameHeader(type, flags, requestId);
        // Single-segment batches need only an offset. Reuse the position already
        // located by Slice for a segmented read to avoid walking its segments again.
        buffer = buffer.IsSingleSegment
            ? buffer.Slice(ProtocolV3Constants.HeaderBytes + payloadLength)
            : buffer.Slice(payload.End);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPlainDataFrame(ProtocolV2FrameType type, ProtocolV2FrameFlags flags, int payloadLength)
    {
        if (type == ProtocolV2FrameType.Request)
        {
            if (flags == ProtocolV2FrameFlags.HasReturn)
                return payloadLength >= ProtocolV3Constants.RequestPrefixBytes;

            const ProtocolV2FrameFlags optional =
                ProtocolV2FrameFlags.HasTimeBudget | ProtocolV2FrameFlags.Cancellable;
            return (flags & ~optional) is (ProtocolV2FrameFlags.HasReturn or
                       ProtocolV2FrameFlags.OneWay or ProtocolV2FrameFlags.None) &&
                   payloadLength >= RequestPrefixBytes(flags);
        }

        return flags == ProtocolV2FrameFlags.None &&
            (type == ProtocolV2FrameType.Response ||
             (type == ProtocolV2FrameType.StreamData && payloadLength >= sizeof(ushort)) ||
             (type == ProtocolV2FrameType.StreamComplete && payloadLength == sizeof(ushort)));
    }

    private static ProtocolV2FrameType ParseType(byte value) => value switch
    {
        (byte)ProtocolV2FrameType.HandshakeRequest => ProtocolV2FrameType.HandshakeRequest,
        (byte)ProtocolV2FrameType.HandshakeResponse => ProtocolV2FrameType.HandshakeResponse,
        (byte)ProtocolV2FrameType.Ping => ProtocolV2FrameType.Ping,
        (byte)ProtocolV2FrameType.Pong => ProtocolV2FrameType.Pong,
        (byte)ProtocolV2FrameType.Request => ProtocolV2FrameType.Request,
        (byte)ProtocolV2FrameType.Response => ProtocolV2FrameType.Response,
        (byte)ProtocolV2FrameType.Cancel => ProtocolV2FrameType.Cancel,
        (byte)ProtocolV2FrameType.StreamData => ProtocolV2FrameType.StreamData,
        (byte)ProtocolV2FrameType.StreamComplete => ProtocolV2FrameType.StreamComplete,
        (byte)ProtocolV2FrameType.WindowUpdate => ProtocolV2FrameType.WindowUpdate,
        (byte)ProtocolV2FrameType.GoAway => ProtocolV2FrameType.GoAway,
        (byte)ProtocolV2FrameType.HealthCheck => ProtocolV2FrameType.HealthCheck,
        (byte)ProtocolV2FrameType.HealthResponse => ProtocolV2FrameType.HealthResponse,
        (byte)ProtocolV2FrameType.ContractManifest => ProtocolV2FrameType.ContractManifest,
        (byte)ProtocolV2FrameType.ResponseCompressionPreferenceUpdate => ProtocolV2FrameType.ResponseCompressionPreferenceUpdate,
        (byte)ProtocolV2FrameType.ResponseCompressionPreferenceAck => ProtocolV2FrameType.ResponseCompressionPreferenceAck,
        (byte)ProtocolV2FrameType.SessionRefreshRequested => ProtocolV2FrameType.SessionRefreshRequested,
        (byte)ContractBindingWire.Bind => ContractBindingWire.Bind,
        (byte)ContractBindingWire.BindAck => ContractBindingWire.BindAck,
        (byte)ContractBindingWire.Release => ContractBindingWire.Release,
        (byte)ContractBindingWire.Invalidated => ContractBindingWire.Invalidated,
        (byte)ContractBindingWire.OneWayInputRequest => ContractBindingWire.OneWayInputRequest,
        (byte)ContractBindingWire.Coordination => ContractBindingWire.Coordination,
        (byte)ContractBindingWire.InventoryQuery => ContractBindingWire.InventoryQuery,
        (byte)ContractBindingWire.InventoryReply => ContractBindingWire.InventoryReply,
        (byte)ContractBindingWire.TargetDeclaration => ContractBindingWire.TargetDeclaration,
        (byte)ContractBindingWire.TargetDeclarationReply => ContractBindingWire.TargetDeclarationReply,
        _ => throw Violation($"Unknown Protocol v3 frame type {value}.")
    };

    private static ProtocolV2FrameFlags ParseFlags(byte value)
    {
        var flags = (ProtocolV2FrameFlags)value;
        if ((flags & ~KnownFlags) != 0)
            throw Violation($"Unknown Protocol v3 frame flag bits 0x{value:X2}.");
        return flags;
    }

    private static void ValidateHeader(
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ulong requestId)
    {
        var controlFrame = type is ProtocolV2FrameType.HandshakeRequest or
            ProtocolV2FrameType.HandshakeResponse or
            ProtocolV2FrameType.Ping or
            ProtocolV2FrameType.Pong or
            ProtocolV2FrameType.GoAway or
            ProtocolV2FrameType.ContractManifest or
            ProtocolV2FrameType.ResponseCompressionPreferenceUpdate or
            ProtocolV2FrameType.ResponseCompressionPreferenceAck or
            ProtocolV2FrameType.SessionRefreshRequested or ContractBindingWire.Release or ContractBindingWire.Invalidated;
        if (controlFrame && requestId != 0)
            throw Violation($"Connection-control frame {type} must use request ID 0.");
        if (!controlFrame && requestId == 0)
            throw Violation($"Frame {type} must use a non-zero request ID.");

        var allowed = type switch
        {
            ProtocolV2FrameType.HandshakeRequest => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.HandshakeResponse => ProtocolV2FrameFlags.Error | ProtocolV2FrameFlags.Truncated,
            ProtocolV2FrameType.Ping => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.Pong => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.Request => ProtocolV2FrameFlags.HasTimeBudget |
                                           ProtocolV2FrameFlags.HasMetadata |
                                           ProtocolV2FrameFlags.Compressed |
                                           ProtocolV2FrameFlags.Cancellable |
                                           ProtocolV2FrameFlags.OneWay |
                                           ProtocolV2FrameFlags.HasReturn,
            ContractBindingWire.OneWayInputRequest => ProtocolV2FrameFlags.HasTimeBudget |
                                             ProtocolV2FrameFlags.HasMetadata |
                                             ProtocolV2FrameFlags.Compressed |
                                             ProtocolV2FrameFlags.Cancellable |
                                             ProtocolV2FrameFlags.OneWay,
            ProtocolV2FrameType.Response => ProtocolV2FrameFlags.HasMetadata |
                                            ProtocolV2FrameFlags.Error |
                                            ProtocolV2FrameFlags.Truncated |
                                            ProtocolV2FrameFlags.Compressed,
            ProtocolV2FrameType.Cancel => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.StreamData => ProtocolV2FrameFlags.Compressed,
            ProtocolV2FrameType.StreamComplete => ProtocolV2FrameFlags.HasMetadata |
                                                  ProtocolV2FrameFlags.Error | ProtocolV2FrameFlags.Truncated,
            ProtocolV2FrameType.WindowUpdate => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.GoAway => ProtocolV2FrameFlags.Error | ProtocolV2FrameFlags.Truncated,
            ProtocolV2FrameType.HealthCheck => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.HealthResponse => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.ContractManifest => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.ResponseCompressionPreferenceUpdate => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.ResponseCompressionPreferenceAck => ProtocolV2FrameFlags.None,
            ProtocolV2FrameType.SessionRefreshRequested => ProtocolV2FrameFlags.None,
            _ => ProtocolV2FrameFlags.None
        };
        if ((flags & ~allowed) != 0)
            throw Violation($"Frame {type} does not allow flags {flags}.");
        if ((flags & ProtocolV2FrameFlags.Truncated) != 0 && (flags & ProtocolV2FrameFlags.Error) == 0)
            throw Violation("Truncated is valid only on an error frame.");
        if ((flags & (ProtocolV2FrameFlags.Error | ProtocolV2FrameFlags.Compressed)) ==
            (ProtocolV2FrameFlags.Error | ProtocolV2FrameFlags.Compressed))
        {
            throw Violation("Error frames cannot carry compressed business payloads.");
        }
        if (type == ProtocolV2FrameType.Request &&
            (flags & (ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.HasReturn)) ==
            (ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.HasReturn))
        {
            throw Violation("One-way requests cannot request a return payload.");
        }
        if (type == ContractBindingWire.OneWayInputRequest && (flags & ProtocolV2FrameFlags.OneWay) == 0)
            throw Violation("A private OneWay input frame must use the OneWay flag.");
    }

    private static void ValidatePayloadShape(
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload,
        SharpLinkProtocolOptions limits)
    {
        switch (type)
        {
            case ProtocolV2FrameType.HandshakeRequest:
                if (payload.Length < 41)
                    throw Violation("HandshakeRequest payload has an invalid bounded length.");
                break;
            case ProtocolV2FrameType.HandshakeResponse:
                if ((flags & ProtocolV2FrameFlags.Error) != 0)
                    ProtocolV2PayloadCodec.ValidateErrorPayload(payload, limits.MaxErrorMessageBytes);
                else
                {
                    if (payload.Length < 23)
                        throw Violation("HandshakeResponse payload has an invalid length.");
                }
                break;
            case ProtocolV2FrameType.Ping:
            case ProtocolV2FrameType.Pong:
                if (payload.Length != sizeof(long))
                    throw Violation($"{type} payload must contain one 64-bit monotonic timestamp.");
                break;
            case ProtocolV2FrameType.Request:
                ValidateRequestPayload(payload, flags, limits.MaxMetadataBytes);
                break;
            case ContractBindingWire.OneWayInputRequest:
                _ = ContractBindingWire.ReadOneWayInputCount(payload);
                ValidateRequestPayload(payload.Slice(1), flags, limits.MaxMetadataBytes);
                break;
            case ProtocolV2FrameType.Response:
                SkipMetadata(ref payload, flags, limits.MaxMetadataBytes);
                if ((flags & ProtocolV2FrameFlags.Error) != 0)
                    ProtocolV2PayloadCodec.ValidateErrorPayload(payload, limits.MaxErrorMessageBytes);
                break;
            case ProtocolV2FrameType.Cancel:
                if (payload.Length > 1)
                    throw Violation("Cancel payload must contain zero or one reason byte.");
                break;
            case ProtocolV2FrameType.StreamData:
                if (payload.Length < sizeof(ushort))
                    throw Violation("StreamData payload is missing its UInt16 stream ID.");
                break;
            case ProtocolV2FrameType.StreamComplete:
                if (payload.Length < sizeof(ushort))
                    throw Violation("StreamComplete stream ID is truncated.");
                payload = payload.Slice(sizeof(ushort));
                SkipMetadata(ref payload, flags, limits.MaxMetadataBytes);
                if ((flags & ProtocolV2FrameFlags.Error) != 0)
                    ProtocolV2PayloadCodec.ValidateErrorPayload(payload, limits.MaxErrorMessageBytes);
                else if (!payload.IsEmpty)
                    throw Violation("Successful StreamComplete has trailing bytes.");
                break;
            case ProtocolV2FrameType.WindowUpdate:
                if (payload.Length != sizeof(ushort) + sizeof(uint))
                    throw Violation("WindowUpdate payload must contain UInt16 stream ID and UInt32 credit.");
                var windowReader = new SequenceReader<byte>(payload);
                if (!windowReader.TryReadLittleEndian(out short _) ||
                    !windowReader.TryReadLittleEndian(out int credit) || credit <= 0)
                {
                    throw Violation("WindowUpdate credit must be between 1 and Int32.MaxValue.");
                }
                break;
            case ProtocolV2FrameType.GoAway:
                if (payload.Length < sizeof(ulong) + 3)
                    throw Violation("GoAway payload is incomplete.");
                ProtocolV2PayloadCodec.ValidateErrorPayload(
                    payload.Slice(sizeof(ulong)), limits.MaxErrorMessageBytes);
                break;
            case ProtocolV2FrameType.HealthCheck:
                if (!payload.IsEmpty)
                    throw Violation("HealthCheck payload must be empty.");
                break;
            case ProtocolV2FrameType.HealthResponse:
                if (payload.Length != 1)
                    throw Violation("HealthResponse payload must contain exactly one status byte.");
                var healthReader = new SequenceReader<byte>(payload);
                if (!healthReader.TryRead(out var status) ||
                    status is not (byte)SharpLinkHealthStatus.Ready and
                    not (byte)SharpLinkHealthStatus.Draining and
                    not (byte)SharpLinkHealthStatus.Unhealthy)
                {
                    throw Violation($"Unknown health status {status}.");
                }
                break;
            case ProtocolV2FrameType.ContractManifest:
                ProtocolV2ContractManifestCodec.ValidatePayloadShape(payload, limits);
                break;
            case ProtocolV2FrameType.ResponseCompressionPreferenceUpdate:
                _ = ProtocolV2PayloadCodec.ReadResponseCompressionPreferenceUpdate(payload);
                break;
            case ProtocolV2FrameType.ResponseCompressionPreferenceAck:
                _ = ProtocolV2PayloadCodec.ReadResponseCompressionPreferenceAck(payload);
                break;
            case ProtocolV2FrameType.SessionRefreshRequested:
                _ = ProtocolV2PayloadCodec.ReadSessionRefreshRequested(payload);
                break;
            case ContractBindingWire.Bind:
                _ = ContractBindingWire.ReadBind(payload);
                break;
            case ContractBindingWire.BindAck:
                _ = ContractBindingWire.ReadAck(payload);
                break;
            case ContractBindingWire.Release:
                _ = ContractBindingWire.ReadRelease(payload);
                break;
        }
    }

    private static int RequestPrefixBytes(ProtocolV2FrameFlags flags)
        => ProtocolV3Constants.RequestPrefixBytes +
            ((flags & ProtocolV2FrameFlags.HasTimeBudget) != 0 ? sizeof(long) : 0);

    private static void ValidateRequestPayload(
        ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        int maxMetadataBytes)
    {
        if (payload.Length < ProtocolV3Constants.RequestPrefixBytes)
            throw Violation("Request payload is shorter than its routing prefix.");
        var prefixBytes = RequestPrefixBytes(flags);
        if (payload.Length < prefixBytes)
            throw Violation("Request deadline field is truncated.");
        if ((flags & ProtocolV2FrameFlags.HasMetadata) == 0)
            return;

        payload = payload.Slice(prefixBytes);
        SkipMetadata(ref payload, flags, maxMetadataBytes);
    }

    private static void SkipMetadata(ref ReadOnlySequence<byte> payload, ProtocolV2FrameFlags flags,
        int maxMetadataBytes)
    {
        if ((flags & ProtocolV2FrameFlags.HasMetadata) == 0)
            return;
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out int length) || length < 0 || length > maxMetadataBytes ||
            length > reader.Remaining)
            throw Violation("Metadata length is invalid, truncated or exceeds the configured limit.");
        payload = payload.Slice(sizeof(int) + length);
    }

    internal static SharpLinkException Violation(string message)
        => new SharpLinkProtocolViolationException(ProtocolViolationReason.MalformedFrame, message);

    internal static SharpLinkException Violation(ProtocolViolationReason reason, string message)
        => new SharpLinkProtocolViolationException(reason, message);

}

/// <summary>Writes SharpLink Protocol v3 frame headers and payload lengths.</summary>
internal static class ProtocolV2FrameWriter
{
    /// <summary>Begins a frame and returns a token that must be ended after writing its payload.</summary>
    internal static ProtocolV2FrameToken BeginFrame(
        IRpcByteBufferWriter writer,
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ulong requestId)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var start = writer.WrittenCount;
        ProtocolV3FrameWriter.WriteHeader(writer.GetSpan(ProtocolV3Constants.HeaderBytes), type, flags,
            RpcFramePriorityClassifier.Classify(type), 0, requestId);
        writer.Advance(ProtocolV3Constants.HeaderBytes);
        return new ProtocolV2FrameToken(start);
    }

    /// <summary>Finishes a frame by backfilling its bounded Int32 payload length.</summary>
    internal static void EndFrame(IRpcByteBufferWriter writer, ProtocolV2FrameToken token)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var length = writer.WrittenCount - token.StartOffset - ProtocolV3Constants.HeaderBytes;
        if (length < 0)
            throw new ArgumentException("Frame token does not belong to this writer.", nameof(token));
        var span = writer.WrittenSpan;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(token.StartOffset + 4, sizeof(int)), length);
    }

    /// <summary>Writes a frame with no payload.</summary>
    internal static void WriteEmptyFrame(
        IRpcByteBufferWriter writer,
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ulong requestId)
    {
        var token = BeginFrame(writer, type, flags, requestId);
        EndFrame(writer, token);
    }
}

/// <summary>Identifies a Protocol v3 frame header awaiting payload length backfill.</summary>
internal readonly record struct ProtocolV2FrameToken(int StartOffset);
