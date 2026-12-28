using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal static class ServerRequestEnvelopeReader
{
    /// <summary>Rebinds arguments only while both the encoded and decoded owners are alive.</summary>
    internal static ServerRequestEnvelope ReadDecoded(
        RpcSession session,
        ReadOnlySequence<byte> decodedPayload,
        ReadOnlySequence<byte> encodedPayload,
        in ServerRequestEnvelope original,
        ProtocolV2FrameFlags flags,
        int maxMetadataBytes,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        // Caller retains both leases and the same flags/limits used for the first parse.
        // Plain requests already allocate nothing; do not add a byte comparison to that path.
        // A changed or fragmented prefix takes the original parser, including all validation.
        if ((flags & ProtocolV2FrameFlags.HasMetadata) != 0 &&
            (session.NegotiatedCapabilities & ProtocolV2Capabilities.Metadata) != 0)
        {
            var metadataOffset = ProtocolV3Constants.RequestPrefixBytes +
                ((flags & ProtocolV2FrameFlags.HasTimeBudget) != 0 ? sizeof(long) : 0);
            var prefixLength = encodedPayload.Length - original.Arguments.Length;
            if (prefixLength >= ProtocolV3Constants.RequestPrefixBytes &&
                prefixLength <= encodedPayload.FirstSpan.Length &&
                prefixLength <= decodedPayload.FirstSpan.Length &&
                encodedPayload.FirstSpan[..(int)prefixLength].SequenceEqual(
                    decodedPayload.FirstSpan[..(int)prefixLength]))
            {
                var metadataReader = new SequenceReader<byte>(encodedPayload.Slice(metadataOffset));
                if (metadataReader.TryReadLittleEndian(out int metadataLength) && metadataLength >= 0 &&
                    metadataLength <= maxMetadataBytes)
                {
                    return original with { Arguments = decodedPayload.Slice(prefixLength) };
                }
            }
        }
        return Read(session, decodedPayload, flags, maxMetadataBytes, timeProvider, original.RpcDeadline);
    }

    internal static ServerRequestEnvelope Read(
        RpcSession session,
        ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        int maxMetadataBytes,
        TimeProvider timeProvider,
        RpcDeadline resolvedDeadline = default)
        => ReadCore(session, payload, flags, maxMetadataBytes, timeProvider, resolvedDeadline, retainedMetadata: null);

    // The admission buffer is an exact copy of a frame this reader already
    // validated. Only share the immutable snapshot; read all slices from the copy.
    internal static ServerRequestEnvelope ReadRetainedAdmissionCopy(
        RpcSession session,
        ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        int maxMetadataBytes,
        TimeProvider timeProvider,
        RpcDeadline resolvedDeadline,
        SharpLinkMetadata? retainedMetadata)
        => ReadCore(session, payload, flags, maxMetadataBytes, timeProvider, resolvedDeadline, retainedMetadata);

    // Inline the layout check so segmented calls pass the sequence and deadline
    // straight to the general reader, without an extra forwarding frame.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ServerRequestEnvelope ReadCore(
        RpcSession session,
        ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        int maxMetadataBytes,
        TimeProvider timeProvider,
        RpcDeadline resolvedDeadline,
        SharpLinkMetadata? retainedMetadata)
    {
        // OneWay changes how the call completes, but the request prefix has the same layout.
        const ProtocolV2FrameFlags plainFlags = ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.OneWay |
            ProtocolV2FrameFlags.Cancellable | ProtocolV2FrameFlags.HasTimeBudget;
        if (payload.IsSingleSegment && (flags & ~plainFlags) == 0)
        {
            ArgumentNullException.ThrowIfNull(timeProvider);
            var span = payload.FirstSpan;
            var timed = (flags & ProtocolV2FrameFlags.HasTimeBudget) != 0;
            var prefixBytes = ProtocolV3Constants.RequestPrefixBytes + (timed ? sizeof(long) : 0);
            if (span.Length >= prefixBytes)
            {
                var ticks = timed
                    ? BinaryPrimitives.ReadInt64LittleEndian(span[ProtocolV3Constants.RequestPrefixBytes..])
                    : 0;
                if (ticks >= 0)
                {
                    var route = ValidateRoute(BinaryPrimitives.ReadUInt64LittleEndian(span));
                    var deadline = timed && !resolvedDeadline.HasValue
                        ? RpcDeadline.Create(TimeSpan.FromTicks(ticks), timeProvider)
                        : resolvedDeadline;
                    return new ServerRequestEnvelope(route, payload.Slice(prefixBytes), deadline, null);
                }
            }
        }

        // Keep all diagnostics, including short prefixes and negative budgets, in one place.
        return ReadWithReader(session, payload, flags, maxMetadataBytes, timeProvider, resolvedDeadline, retainedMetadata);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ServerRequestEnvelope ReadWithReader(
        RpcSession session,
        ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        int maxMetadataBytes,
        TimeProvider timeProvider,
        RpcDeadline resolvedDeadline,
        SharpLinkMetadata? retainedMetadata)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out long raw))
        {
            throw new SharpLinkProtocolViolationException(
                ProtocolViolationReason.MalformedFrame,
                "Request routing prefix is truncated.");
        }

        var route = ValidateRoute(unchecked((ulong)raw));
        var deadline = resolvedDeadline;
        if ((flags & ProtocolV2FrameFlags.HasTimeBudget) != 0)
        {
            if (!reader.TryReadLittleEndian(out long timeBudgetTicks))
            {
                throw new SharpLinkProtocolViolationException(
                    ProtocolViolationReason.MalformedFrame,
                    "Request time budget is truncated.");
            }
            if (timeBudgetTicks < 0)
            {
                throw new SharpLinkProtocolViolationException(
                    ProtocolViolationReason.MalformedFrame,
                    "Request time budget cannot be negative.");
            }
            if (!deadline.HasValue)
                deadline = RpcDeadline.Create(TimeSpan.FromTicks(timeBudgetTicks), timeProvider);
        }

        SharpLinkMetadata? metadata = null;
        if ((flags & ProtocolV2FrameFlags.HasMetadata) != 0)
        {
            if ((session.NegotiatedCapabilities & ProtocolV2Capabilities.Metadata) == 0)
            {
                throw new SharpLinkProtocolViolationException(
                    ProtocolViolationReason.ProtocolState,
                    "Request metadata was not negotiated during handshake.");
            }
            if (!reader.TryReadLittleEndian(out int metadataLength) || metadataLength < 0 ||
                metadataLength > maxMetadataBytes ||
                reader.Remaining < metadataLength)
            {
                throw new SharpLinkProtocolViolationException(
                    ProtocolViolationReason.MalformedFrame,
                    "Request metadata length is invalid.");
            }
            metadata = retainedMetadata ?? ProtocolV2PayloadCodec.ReadMetadata(
                reader.Sequence.Slice(reader.Position, metadataLength));
            reader.Advance(metadataLength);
        }

        return new ServerRequestEnvelope(
            route,
            reader.UnreadSequence,
            deadline,
            metadata);
    }

    private static RpcRouteId ValidateRoute(ulong raw)
    {
        var route = RpcRouteId.FromRaw(raw);
        return route.IsValid ? route : throw new SharpLinkProtocolViolationException(
            ProtocolViolationReason.MalformedFrame, "Request route has a zero slot or generation.");
    }
}

internal readonly record struct ServerRequestEnvelope(
    RpcRouteId RouteId,
    ReadOnlySequence<byte> Arguments,
    RpcDeadline RpcDeadline,
    SharpLinkMetadata? Metadata);
