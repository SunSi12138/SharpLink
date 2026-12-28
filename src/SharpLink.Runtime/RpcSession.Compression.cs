namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal string? CompressionProfile
        => Volatile.Read(ref _protocolState).Options?.CompressionBinding?.WireProfile;

    // The caller retains the original throughout compression. Only a beneficial
    // candidate transfers out of this method.
    private IRpcByteBufferWriter? TryCompressOutboundPacket(
        IRpcByteBufferWriter packet,
        CancellationToken cancellationToken)
    {
        var protocolState = Volatile.Read(ref _protocolState);
        var compressionBinding = protocolState.Options?.CompressionBinding;
        var provider = compressionBinding?.Provider;
        if (provider is null)
            return null;
        var compressionProfile = compressionBinding?.WireProfile;
        var maxFramePayloadBytes = protocolState.Options!.MaxFramePayloadBytes;

        var written = packet.WrittenSpan;
        if (written.Length < ProtocolV3Constants.HeaderBytes)
            return null;
        var type = (ProtocolV2FrameType)written[1];
        var flags = (ProtocolV2FrameFlags)written[2];
        if ((flags & (ProtocolV2FrameFlags.Compressed | ProtocolV2FrameFlags.Error)) != 0)
            return null;

        var payloadMemory = packet.WrittenMemory[ProtocolV3Constants.HeaderBytes..];
        var payload = new ReadOnlySequence<byte>(payloadMemory);
        var prefixLength = GetBusinessPrefixLength(type, flags, payload);
        if (prefixLength < 0)
            return null;
        var originalLength = checked((int)payload.Length - prefixLength);
        if ((long)prefixLength + originalLength > maxFramePayloadBytes)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Outbound frame payload exceeds the negotiated {maxFramePayloadBytes}-byte limit.");
        }
        var policy = _compressionSendPolicyState.Current;
        if (!policy.Enabled)
            return null;
        if (Role == RpcSessionRole.Server &&
            !Volatile.Read(ref _appliedResponseCompressionPreference).Allowed)
        {
            return null;
        }
        if (originalLength == 0 || originalLength < policy.MinimumPayloadBytes)
            return null;

        var candidate = RuntimeContext.Buffers.Rent(
            checked(ProtocolV3Constants.HeaderBytes + maxFramePayloadBytes));
        try
        {
            candidate.Write(packet.WrittenSpan[..(ProtocolV3Constants.HeaderBytes + prefixLength)]);
            candidate.WrittenSpan[2] |= (byte)ProtocolV2FrameFlags.Compressed;
            var originalLengthSpan = candidate.GetSpan(sizeof(uint));
            BinaryPrimitives.WriteUInt32LittleEndian(originalLengthSpan, checked((uint)originalLength));
            candidate.Advance(sizeof(uint));

            var compressedStart = candidate.WrittenCount;
            var maxCompressedBytes = maxFramePayloadBytes - prefixLength - sizeof(uint);
            bool compressed;
            try
            {
                compressed = provider.TryCompress(
                    payload.Slice(prefixLength),
                    candidate,
                    maxCompressedBytes,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new SharpLinkCompressionProviderException(
                    SharpLinkErrorCode.Internal,
                    $"Compression provider '{compressionProfile}' failed before the frame was queued.",
                    exception);
            }

            if (compressed && policy.IsBeneficial(
                    originalLength,
                    checked(candidate.WrittenCount - compressedStart + sizeof(uint))))
            {
                var candidatePayloadLength = candidate.WrittenCount - ProtocolV3Constants.HeaderBytes;
                BinaryPrimitives.WriteInt32LittleEndian(
                    candidate.WrittenSpan.Slice(4, sizeof(int)),
                    candidatePayloadLength);
                return candidate;
            }
        }
        catch (Exception failure)
        {
            ReturnUnpublishedFrame(candidate, failure);
            throw;
        }

        RuntimeContext.Buffers.Return(candidate);
        return null;
    }

    internal ReadOnlySequence<byte> DecodeInboundPayload(
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload,
        CancellationToken cancellationToken,
        out IRpcByteBufferWriter? owner)
    {
        owner = null;
        if ((flags & ProtocolV2FrameFlags.Compressed) == 0)
            return payload;

        var protocolState = Volatile.Read(ref _protocolState);
        ValidateInboundPayloadEnvelope(protocolState, type, flags, payload);

        var compressionBinding = protocolState.Options?.CompressionBinding;
        var provider = compressionBinding?.Provider;
        if (provider is null)
            throw ProtocolV2FrameParser.Violation("A compressed frame has no negotiated provider.");
        var compressionProfile = compressionBinding?.WireProfile;

        var prefixLength = GetBusinessPrefixLength(type, flags, payload);

        var compressedEnvelope = payload.Slice(prefixLength);
        var lengthReader = new SequenceReader<byte>(compressedEnvelope);
        if (!lengthReader.TryReadLittleEndian(out int originalLengthBits))
            throw ProtocolV2FrameParser.Violation("Compressed payload original length is truncated.");
        var originalLengthUnsigned = unchecked((uint)originalLengthBits);
        var originalLength = checked((int)originalLengthUnsigned);

        var compressedBody = compressedEnvelope.Slice(sizeof(uint));
        owner = RuntimeContext.Buffers.Rent(checked(prefixLength + originalLength));
        try
        {
            if (prefixLength != 0)
            {
                foreach (var segment in payload.Slice(0, prefixLength))
                    owner.Write(segment.Span);
            }
            var outputStart = owner.WrittenCount;
            try
            {
                provider.Decompress(
                    compressedBody,
                    owner,
                    originalLength,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.DataLoss,
                    $"Compressed payload for '{compressionProfile}' is truncated, corrupt, or exceeds its declared length.",
                    exception);
            }
            catch (Exception exception)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.Internal,
                    $"Compression provider '{compressionProfile}' failed while decoding a frame.",
                    exception);
            }

            var actualWritten = owner.WrittenCount - outputStart;
            if (actualWritten != originalLength)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.DataLoss,
                    "Compressed payload does not match its declared original length.");
            }
            return new ReadOnlySequence<byte>(owner.WrittenMemory);
        }
        catch
        {
            RuntimeContext.Buffers.Return(owner);
            owner = null;
            throw;
        }
    }

    internal void ValidateInboundPayloadEnvelope(
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload)
    {
        if ((flags & ProtocolV2FrameFlags.Compressed) == 0)
            return;
        ValidateInboundPayloadEnvelope(Volatile.Read(ref _protocolState), type, flags, payload);
    }

    private static void ValidateInboundPayloadEnvelope(
        RpcSessionProtocolState protocolState,
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload)
    {
        var options = protocolState.Options;
        if (options?.CompressionBinding?.Provider is null ||
            (options.Capabilities & ProtocolV2Capabilities.Compression) == 0)
        {
            throw ProtocolV2FrameParser.Violation(
                "A compressed frame was received without negotiated compression.");
        }

        var prefixLength = GetBusinessPrefixLength(type, flags, payload);
        if (prefixLength < 0)
            throw ProtocolV2FrameParser.Violation($"Frame {type} cannot carry compressed payload data.");
        if (payload.Length < prefixLength + sizeof(uint))
            throw ProtocolV2FrameParser.Violation("Compressed payload is missing its original length.");
        var reader = new SequenceReader<byte>(payload.Slice(prefixLength));
        if (!reader.TryReadLittleEndian(out int originalLengthBits))
            throw ProtocolV2FrameParser.Violation("Compressed payload original length is truncated.");
        var originalLength = unchecked((uint)originalLengthBits);
        if (originalLength == 0 || originalLength > int.MaxValue)
            throw ProtocolV2FrameParser.Violation("Compressed payload original length is outside the supported range.");
        if ((long)prefixLength + originalLength > options.MaxFramePayloadBytes)
        {
            throw ProtocolV2FrameParser.Violation(
                "Compressed payload original length exceeds the negotiated frame limit.");
        }
    }

    internal void ReturnDecodedPayload(IRpcByteBufferWriter? owner)
    {
        if (owner is not null)
            RuntimeContext.Buffers.Return(owner);
    }

    internal static ushort ReadCompressedStreamId(ReadOnlySequence<byte> payload)
    {
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out short streamIdBits))
            throw ProtocolV2FrameParser.Violation("Compressed StreamData stream ID is truncated.");
        return unchecked((ushort)streamIdBits);
    }

    internal static int ReadCompressedOriginalLength(
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload)
    {
        var prefixLength = GetBusinessPrefixLength(type, flags, payload);
        var reader = new SequenceReader<byte>(payload.Slice(prefixLength));
        if (!reader.TryReadLittleEndian(out int originalLengthBits))
            throw ProtocolV2FrameParser.Violation("Compressed payload original length is truncated.");
        return checked((int)unchecked((uint)originalLengthBits));
    }

    internal static int ReadCompressedDecodedPayloadLength(
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload)
    {
        var prefixLength = GetBusinessPrefixLength(type, flags, payload);
        var originalLength = ReadCompressedOriginalLength(type, flags, payload);
        return checked(prefixLength + originalLength);
    }

    private static int GetBusinessPrefixLength(
        ProtocolV2FrameType type,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload)
    {
        if (type == ProtocolV2FrameType.Response)
        {
            if ((flags & ProtocolV2FrameFlags.HasMetadata) == 0)
                return 0;
            var response = new SequenceReader<byte>(payload);
            if (!response.TryReadLittleEndian(out int length) || length < 0 || length > response.Remaining)
                throw ProtocolV2FrameParser.Violation("Response metadata length is invalid.");
            return checked(sizeof(int) + length);
        }
        if (type == ProtocolV2FrameType.StreamData)
        {
            if (payload.Length < sizeof(ushort))
                throw ProtocolV2FrameParser.Violation("StreamData stream ID is truncated.");
            return sizeof(ushort);
        }
        if (!ContractBindingWire.IsRequestFrame(type))
            return -1;

        var reader = new SequenceReader<byte>(payload);
        var routingBytes = ProtocolV3Constants.RequestPrefixBytes + (type == ContractBindingWire.OneWayInputRequest ? 1 : 0);
        if (reader.Remaining < routingBytes)
            throw ProtocolV2FrameParser.Violation("Request routing prefix is truncated.");
        reader.Advance(routingBytes);
        if ((flags & ProtocolV2FrameFlags.HasTimeBudget) != 0)
        {
            if (reader.Remaining < sizeof(long))
                throw ProtocolV2FrameParser.Violation("Request deadline is truncated.");
            reader.Advance(sizeof(long));
        }
        if ((flags & ProtocolV2FrameFlags.HasMetadata) != 0)
        {
            if (!reader.TryReadLittleEndian(out int metadataLength) || metadataLength < 0 ||
                reader.Remaining < metadataLength)
            {
                throw ProtocolV2FrameParser.Violation("Request metadata length is invalid.");
            }
            reader.Advance(metadataLength);
        }
        return checked((int)(payload.Length - reader.Remaining));
    }
}

internal sealed class SharpLinkCompressionProviderException : SharpLinkException
{
    internal SharpLinkCompressionProviderException(
        SharpLinkErrorCode code,
        string message,
        Exception? innerException = null)
        : base(code, message, innerException)
    {
    }
}
