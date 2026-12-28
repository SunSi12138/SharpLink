namespace SharpLink.Runtime;

internal static partial class ProtocolV2PayloadCodec
{
    private const int HandshakeRequestFixedBytes =
        sizeof(ushort) + sizeof(ulong) + sizeof(ulong) + sizeof(int) + sizeof(int) + sizeof(int) +
        sizeof(ulong) + sizeof(byte);
    private const int HandshakeResponseBytes =
        sizeof(ushort) + sizeof(ulong) + sizeof(int) + sizeof(int) + sizeof(int);

    internal static int GetRequestBytes(in ProtocolV2HandshakeRequest request)
    {
        var length = HandshakeRequestFixedBytes + 1L + GetVarUInt32Length((uint)request.AuthenticationPayload.Length)
            + request.AuthenticationPayload.Length;
        foreach (var profile in request.CompressionProfiles.Span)
            length += 1 + profile.Length;
        if (length > request.MaxFramePayloadBytes)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Handshake exceeds the frame limit.");
        return (int)length;
    }

    internal static int GetResponseBytes(string? compressionProfile)
        => HandshakeResponseBytes + 1 + (compressionProfile?.Length ?? 0);

    /// <summary>Writes a bounded handshake request payload.</summary>
    internal static void WriteHandshakeRequest(
        IBufferWriter<byte> writer,
        in ProtocolV2HandshakeRequest request,
        SharpLinkProtocolOptions limits)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(limits);
        if ((request.RequiredCapabilities & ~request.SupportedCapabilities) != 0)
        {
            throw new ArgumentException(
                "Required handshake capabilities must also be advertised as supported.",
                nameof(request));
        }
        ValidateLocalLimits(request.MaxFramePayloadBytes, request.StreamReceiveWindowBytes,
            request.ConnectionReceiveWindowBytes);
        if (request.AuthenticationPayload.Length > limits.MaxMetadataBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(request),
                $"Authentication payload exceeds the {limits.MaxMetadataBytes}-byte handshake limit.");
        }

        ValidateCompressionProfiles(request.CompressionProfiles.Span);

        WriteUInt16(writer, request.MinorVersion);
        WriteUInt64(writer, (ulong)request.SupportedCapabilities);
        WriteUInt64(writer, (ulong)request.RequiredCapabilities);
        WriteInt32(writer, request.MaxFramePayloadBytes);
        WriteInt32(writer, request.StreamReceiveWindowBytes);
        WriteInt32(writer, request.ConnectionReceiveWindowBytes);
        WriteUInt64(writer, request.ResponseCompressionPreferenceGeneration);
        WriteByte(writer, request.AllowResponseCompression ? (byte)1 : (byte)0);
        WriteCompressionProfiles(writer, request.CompressionProfiles.Span);
        WriteVarUInt32(writer, checked((uint)request.AuthenticationPayload.Length));
        writer.Write(request.AuthenticationPayload.Span);
    }

    /// <summary>Reads and validates a complete handshake request payload.</summary>
    internal static ProtocolV2HandshakeRequest ReadHandshakeRequest(
        ReadOnlySequence<byte> payload,
        SharpLinkProtocolOptions limits)
        => ReadHandshakeRequest(payload, limits, out _);

    internal static ProtocolV2HandshakeRequest ReadHandshakeRequest(
        ReadOnlySequence<byte> payload,
        SharpLinkProtocolOptions limits,
        out HandshakeOffer offer)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (payload.Length < HandshakeRequestFixedBytes + 2 || payload.Length > limits.MaxFramePayloadBytes)
            throw ProtocolV2FrameParser.Violation("HandshakeRequest payload is incomplete.");
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out short minorBits) ||
            !reader.TryReadLittleEndian(out long supportedBits) ||
            !reader.TryReadLittleEndian(out long requiredBits) ||
            !reader.TryReadLittleEndian(out int maxFrame) ||
            !reader.TryReadLittleEndian(out int streamWindow) ||
            !reader.TryReadLittleEndian(out int connectionWindow) ||
            !reader.TryReadLittleEndian(out long responsePreferenceGenerationBits) ||
            !reader.TryRead(out var allowResponseCompressionRaw))
        {
            throw ProtocolV2FrameParser.Violation("HandshakeRequest payload is truncated.");
        }
        if (allowResponseCompressionRaw > 1)
            throw ProtocolV2FrameParser.Violation("Handshake response-compression preference is invalid.");
        var compressionProfiles = ReadCompressionProfiles(ref reader);
        if (!TryReadVarUInt32(ref reader, out var authLength))
            throw ProtocolV2FrameParser.Violation("Handshake authentication payload length is truncated.");
        ValidatePeerLimits(maxFrame, streamWindow, connectionWindow);
        if (authLength > limits.MaxMetadataBytes)
            throw ProtocolV2FrameParser.Violation($"Authentication payload exceeds {limits.MaxMetadataBytes} bytes.");
        if (reader.Remaining < authLength)
            throw ProtocolV2FrameParser.Violation("Handshake authentication payload length does not match the frame.");

        var auth = authLength == 0
            ? ReadOnlyMemory<byte>.Empty
            : reader.Sequence.Slice(reader.Position, authLength).ToArray();
        reader.Advance(authLength);
        offer = HandshakeOffer.Read(reader.UnreadSequence, limits.MaxHandshakeBindEntries);
        var supportedCapabilities = (ProtocolV2Capabilities)unchecked((ulong)supportedBits);
        var requiredCapabilities = (ProtocolV2Capabilities)unchecked((ulong)requiredBits);
        if (!offer.Exposed.IsEmpty && (supportedCapabilities & ProtocolV2Capabilities.PeerBidirectionalRpc) == 0)
            throw ProtocolV2FrameParser.Violation("A peer service summary requires the Peer RPC capability.");
        if ((requiredCapabilities & ~supportedCapabilities) != 0)
        {
            throw ProtocolV2FrameParser.Violation(
                "Required handshake capabilities were not included in the supported capability set.");
        }
        return new ProtocolV2HandshakeRequest(
            unchecked((ushort)minorBits),
            supportedCapabilities,
            requiredCapabilities,
            maxFrame,
            streamWindow,
            connectionWindow,
            auth,
            compressionProfiles,
            unchecked((ulong)responsePreferenceGenerationBits),
            allowResponseCompressionRaw != 0);
    }

    /// <summary>Writes a negotiated handshake response payload.</summary>
    internal static void WriteHandshakeResponse(
        IBufferWriter<byte> writer,
        in ProtocolV2HandshakeResponse response)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ValidateRecognizedCapabilities(response.NegotiatedCapabilities, nameof(response));
        ValidateOutboundCompressionSelection(response);
        ValidateLocalLimits(response.MaxFramePayloadBytes, response.StreamReceiveWindowBytes,
            response.ConnectionReceiveWindowBytes);
        WriteUInt16(writer, response.MinorVersion);
        WriteUInt64(writer, (ulong)response.NegotiatedCapabilities);
        WriteInt32(writer, response.MaxFramePayloadBytes);
        WriteInt32(writer, response.StreamReceiveWindowBytes);
        WriteInt32(writer, response.ConnectionReceiveWindowBytes);
        if (response.CompressionProfile is null)
        {
            WriteByte(writer, 0);
        }
        else
        {
            SharpLinkCompressionProfile.Validate(response.CompressionProfile, nameof(response));
            WriteByte(writer, checked((byte)response.CompressionProfile.Length));
            WriteAscii(writer, response.CompressionProfile);
        }
    }

    /// <summary>Reads a negotiated handshake response payload.</summary>
    internal static ProtocolV2HandshakeResponse ReadHandshakeResponse(
        ReadOnlySequence<byte> payload,
        SharpLinkProtocolOptions limits)
        => ReadHandshakeResponse(payload, limits, out _);

    internal static ProtocolV2HandshakeResponse ReadHandshakeResponse(
        ReadOnlySequence<byte> payload,
        SharpLinkProtocolOptions limits,
        out ContractBindAck[] bindings)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (payload.Length < HandshakeResponseBytes + 1 ||
            payload.Length > limits.MaxFramePayloadBytes)
            throw ProtocolV2FrameParser.Violation("HandshakeResponse payload has an invalid length.");
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out short minorBits) ||
            !reader.TryReadLittleEndian(out long capabilitiesBits) ||
            !reader.TryReadLittleEndian(out int maxFrame) ||
            !reader.TryReadLittleEndian(out int streamWindow) ||
            !reader.TryReadLittleEndian(out int connectionWindow) ||
            !reader.TryRead(out var profileLength))
        {
            throw ProtocolV2FrameParser.Violation("HandshakeResponse payload is truncated.");
        }
        if (reader.Remaining < profileLength || profileLength > SharpLinkCompressionProfile.MaxAsciiBytes)
            throw ProtocolV2FrameParser.Violation("HandshakeResponse compression token length does not match the frame.");
        var profile = profileLength == 0 ? null : ReadCompressionProfile(ref reader, profileLength);
        ValidatePeerLimits(maxFrame, streamWindow, connectionWindow);
        var negotiatedCapabilities = (ProtocolV2Capabilities)unchecked((ulong)capabilitiesBits);
        if ((negotiatedCapabilities & ~RecognizedCapabilities) != 0)
            throw ProtocolV2FrameParser.Violation("HandshakeResponse negotiated unknown capabilities.");
        var response = new ProtocolV2HandshakeResponse(
            unchecked((ushort)minorBits),
            negotiatedCapabilities,
            maxFrame,
            streamWindow,
            connectionWindow,
            profile);
        ValidateInboundCompressionSelection(response);
        bindings = HandshakeOffer.ReadResults(reader.UnreadSequence, limits.MaxHandshakeBindEntries);
        return response;
    }
}
