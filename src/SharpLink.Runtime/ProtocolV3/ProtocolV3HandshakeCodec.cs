using System.Buffers;
using System.Buffers.Binary;

namespace SharpLink.Runtime;

/// <summary>
/// Encodes, decodes, and evaluates Protocol v3 zero-RTT handshake piggyback bindings (RFC-001 §3.4).
/// </summary>
internal static class ProtocolV3HandshakeCodec
{
    internal static void WriteHandshakeRequest(
        IBufferWriter<byte> writer,
        in ProtocolV3HandshakeRequest request,
        int maxMetadataBytes,
        int maxHandshakeBindEntries = ProtocolV3Constants.DefaultMaxHandshakeBindEntries)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (request.AuthenticationPayload.Length > maxMetadataBytes)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Authentication payload exceeds the {maxMetadataBytes}-byte handshake limit.");
        }

        var desired = request.DesiredContracts.Span;
        ValidateBindEntryBudget(desired, maxHandshakeBindEntries);

        WriteUInt16(writer, ProtocolV3Constants.MajorVersion);
        WriteUInt16(writer, request.MinorVersion);
        WriteUInt64(writer, (ulong)request.SupportedCapabilities);
        WriteUInt64(writer, (ulong)request.RequiredCapabilities);
        WriteInt32(writer, request.MaxFramePayloadBytes);
        WriteInt32(writer, request.StreamReceiveWindowBytes);
        WriteInt32(writer, request.ConnectionReceiveWindowBytes);
        WriteInt32(writer, request.AuthenticationPayload.Length);
        if (!request.AuthenticationPayload.IsEmpty)
        {
            var dest = writer.GetSpan(request.AuthenticationPayload.Length);
            request.AuthenticationPayload.Span.CopyTo(dest);
            writer.Advance(request.AuthenticationPayload.Length);
        }

        WriteInt32(writer, desired.Length);
        for (var i = 0; i < desired.Length; i++)
        {
            var entry = desired[i];
            var hashes = entry.MethodSignatureHashes.Span;
            WriteInt64(writer, entry.ContractId);
            WriteByte(writer, entry.Required ? (byte)1 : (byte)0);
            WriteInt32(writer, hashes.Length);
            for (var m = 0; m < hashes.Length; m++)
                WriteUInt64(writer, hashes[m]);
        }
    }

    internal static ProtocolV3HandshakeRequest ReadHandshakeRequest(
        ReadOnlySequence<byte> payload,
        int maxMetadataBytes,
        int maxHandshakeBindEntries = ProtocolV3Constants.DefaultMaxHandshakeBindEntries)
    {
        var reader = new SequenceReader<byte>(payload);
        var major = ReadUInt16(ref reader, "major version");
        if (major != ProtocolV3Constants.MajorVersion)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.Unimplemented,
                $"Unsupported Protocol major version {major}; expected {ProtocolV3Constants.MajorVersion}.");
        }

        var minor = ReadUInt16(ref reader, "minor version");
        var supported = (ProtocolV3Capabilities)ReadUInt64(ref reader, "supported capabilities");
        var required = (ProtocolV3Capabilities)ReadUInt64(ref reader, "required capabilities");
        var maxFrame = ReadInt32(ref reader, "max frame payload");
        var streamWindow = ReadInt32(ref reader, "stream window");
        var connWindow = ReadInt32(ref reader, "connection window");
        var authLength = ReadInt32(ref reader, "auth length");
        if (authLength < 0 || authLength > maxMetadataBytes || reader.Remaining < authLength)
            throw ProtocolV2FrameParser.Violation("Handshake authentication payload length is invalid.");

        var authBytes = authLength == 0 ? Array.Empty<byte>() : new byte[authLength];
        if (authLength > 0 && !reader.TryCopyTo(authBytes))
            throw ProtocolV2FrameParser.Violation("Handshake authentication payload is truncated.");
        reader.Advance(authLength);

        var contractCount = ReadInt32(ref reader, "desired contract count");
        if (contractCount < 0 || contractCount > maxHandshakeBindEntries)
        {
            throw ProtocolV2FrameParser.Violation(
                $"Handshake desired contract count {contractCount} exceeds maximum {maxHandshakeBindEntries}.");
        }

        var desired = contractCount == 0
            ? Array.Empty<ProtocolV3DesiredContractBind>()
            : new ProtocolV3DesiredContractBind[contractCount];
        var totalMethods = 0;
        for (var i = 0; i < contractCount; i++)
        {
            var contractId = ReadInt64(ref reader, "contract id");
            if (!reader.TryRead(out var requiredByte) || requiredByte > 1)
                throw ProtocolV2FrameParser.Violation("Handshake desired contract required flag is invalid.");
            var methodCount = ReadInt32(ref reader, "method hash count");
            if (methodCount < 0 || methodCount > maxHandshakeBindEntries)
                throw ProtocolV2FrameParser.Violation("Handshake desired method count is out of bounds.");
            totalMethods = checked(totalMethods + methodCount);
            if (totalMethods > maxHandshakeBindEntries)
            {
                throw ProtocolV2FrameParser.Violation(
                    $"Handshake piggyback method count {totalMethods} exceeds maximum {maxHandshakeBindEntries}.");
            }

            var hashes = methodCount == 0 ? Array.Empty<ulong>() : new ulong[methodCount];
            for (var m = 0; m < methodCount; m++)
                hashes[m] = ReadUInt64(ref reader, "method signature hash");
            desired[i] = new ProtocolV3DesiredContractBind(contractId, hashes, requiredByte == 1);
        }

        if (reader.Remaining != 0)
            throw ProtocolV2FrameParser.Violation("Protocol v3 handshake request has trailing bytes.");

        return new ProtocolV3HandshakeRequest(
            minor,
            supported,
            required,
            maxFrame,
            streamWindow,
            connWindow,
            authBytes,
            desired);
    }

    internal static void WriteHandshakeResponse(
        IBufferWriter<byte> writer,
        in ProtocolV3HandshakeResponse response,
        int maxHandshakeBindEntries = ProtocolV3Constants.DefaultMaxHandshakeBindEntries)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var bound = response.BoundContracts.Span;
        if (bound.Length > maxHandshakeBindEntries)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Handshake bound contract count {bound.Length} exceeds maximum {maxHandshakeBindEntries}.");
        }

        WriteUInt16(writer, ProtocolV3Constants.MajorVersion);
        WriteUInt16(writer, response.MinorVersion);
        WriteUInt64(writer, (ulong)response.NegotiatedCapabilities);
        WriteInt32(writer, response.MaxFramePayloadBytes);
        WriteInt32(writer, response.StreamReceiveWindowBytes);
        WriteInt32(writer, response.ConnectionReceiveWindowBytes);
        WriteInt32(writer, bound.Length);

        var totalRoutes = 0;
        for (var i = 0; i < bound.Length; i++)
        {
            var entry = bound[i];
            var routes = entry.RouteIds.Span;
            totalRoutes = checked(totalRoutes + routes.Length);
            if (totalRoutes > maxHandshakeBindEntries)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.ResourceExhausted,
                    $"Handshake bound route count {totalRoutes} exceeds maximum {maxHandshakeBindEntries}.");
            }

            WriteInt64(writer, entry.ContractId);
            WriteUInt64(writer, entry.Generation);
            WriteInt32(writer, entry.FailureCode.HasValue ? (int)entry.FailureCode.Value : -1);
            WriteInt32(writer, routes.Length);
            for (var r = 0; r < routes.Length; r++)
                WriteUInt64(writer, routes[r].RawValue);
        }
    }

    internal static ProtocolV3HandshakeResponse ReadHandshakeResponse(
        ReadOnlySequence<byte> payload,
        int maxHandshakeBindEntries = ProtocolV3Constants.DefaultMaxHandshakeBindEntries)
    {
        var reader = new SequenceReader<byte>(payload);
        var major = ReadUInt16(ref reader, "major version");
        if (major != ProtocolV3Constants.MajorVersion)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.Unimplemented,
                $"Unsupported Protocol major version {major}; expected {ProtocolV3Constants.MajorVersion}.");
        }

        var minor = ReadUInt16(ref reader, "minor version");
        var caps = (ProtocolV3Capabilities)ReadUInt64(ref reader, "negotiated capabilities");
        var maxFrame = ReadInt32(ref reader, "max frame payload");
        var streamWindow = ReadInt32(ref reader, "stream window");
        var connWindow = ReadInt32(ref reader, "connection window");
        var count = ReadInt32(ref reader, "bound contract count");
        if (count < 0 || count > maxHandshakeBindEntries)
            throw ProtocolV2FrameParser.Violation("Handshake bound contract count exceeds maximum.");

        var bound = count == 0
            ? Array.Empty<ProtocolV3BoundContractResult>()
            : new ProtocolV3BoundContractResult[count];
        var totalRoutes = 0;
        for (var i = 0; i < count; i++)
        {
            var contractId = ReadInt64(ref reader, "contract id");
            var generation = ReadUInt64(ref reader, "generation");
            var statusRaw = ReadInt32(ref reader, "status");
            SharpLinkErrorCode? failureCode = statusRaw == -1 ? null : (SharpLinkErrorCode)statusRaw;
            var routeCount = ReadInt32(ref reader, "route count");
            if (routeCount < 0 || routeCount > maxHandshakeBindEntries)
                throw ProtocolV2FrameParser.Violation("Handshake bound route count is out of bounds.");
            totalRoutes = checked(totalRoutes + routeCount);
            if (totalRoutes > maxHandshakeBindEntries)
                throw ProtocolV2FrameParser.Violation("Handshake bound route count exceeds maximum.");

            var routes = routeCount == 0 ? Array.Empty<RpcRouteId>() : new RpcRouteId[routeCount];
            for (var r = 0; r < routeCount; r++)
                routes[r] = RpcRouteId.FromRaw(ReadUInt64(ref reader, "route id"));
            bound[i] = new ProtocolV3BoundContractResult(contractId, generation, failureCode, routes);
        }

        if (reader.Remaining != 0)
            throw ProtocolV2FrameParser.Violation("Protocol v3 handshake response has trailing bytes.");

        return new ProtocolV3HandshakeResponse(minor, caps, maxFrame, streamWindow, connWindow, bound);
    }

    /// <summary>
    /// Evaluates desired zero-RTT handshake contract bindings against a server-side binder,
    /// failing fast with <see cref="SharpLinkErrorCode.FailedPrecondition"/> if any required contract fails.
    /// </summary>
    internal static ProtocolV3BoundContractResult[] EvaluatePiggybackBinds(
        ReadOnlySpan<ProtocolV3DesiredContractBind> desired,
        Func<ProtocolV3DesiredContractBind, ProtocolV3BoundContractResult> binder,
        int maxHandshakeBindEntries = ProtocolV3Constants.DefaultMaxHandshakeBindEntries)
    {
        ArgumentNullException.ThrowIfNull(binder);
        ValidateBindEntryBudget(desired, maxHandshakeBindEntries);
        if (desired.IsEmpty)
            return [];

        var results = new ProtocolV3BoundContractResult[desired.Length];
        for (var i = 0; i < desired.Length; i++)
        {
            var entry = desired[i];
            var result = binder(entry);
            if (entry.Required && !result.IsSuccess)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.FailedPrecondition,
                    $"Required contract {entry.ContractId} failed zero-RTT handshake binding with {result.FailureCode}.");
            }
            results[i] = result;
        }
        return results;
    }

    private static void ValidateBindEntryBudget(
        ReadOnlySpan<ProtocolV3DesiredContractBind> desired,
        int maxHandshakeBindEntries)
    {
        if (desired.Length > maxHandshakeBindEntries)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Handshake desired contract count {desired.Length} exceeds maximum {maxHandshakeBindEntries}.");
        }

        var totalMethods = 0;
        for (var i = 0; i < desired.Length; i++)
        {
            totalMethods = checked(totalMethods + desired[i].MethodSignatureHashes.Length);
            if (totalMethods > maxHandshakeBindEntries)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.ResourceExhausted,
                    $"Handshake piggyback method count {totalMethods} exceeds maximum {maxHandshakeBindEntries}.");
            }
        }
    }

    private static void WriteByte(IBufferWriter<byte> w, byte v) { w.GetSpan(1)[0] = v; w.Advance(1); }
    private static void WriteUInt16(IBufferWriter<byte> w, ushort v) { BinaryPrimitives.WriteUInt16LittleEndian(w.GetSpan(2), v); w.Advance(2); }
    private static void WriteInt32(IBufferWriter<byte> w, int v) { BinaryPrimitives.WriteInt32LittleEndian(w.GetSpan(4), v); w.Advance(4); }
    private static void WriteInt64(IBufferWriter<byte> w, long v) { BinaryPrimitives.WriteInt64LittleEndian(w.GetSpan(8), v); w.Advance(8); }
    private static void WriteUInt64(IBufferWriter<byte> w, ulong v) { BinaryPrimitives.WriteUInt64LittleEndian(w.GetSpan(8), v); w.Advance(8); }

    private static ushort ReadUInt16(ref SequenceReader<byte> r, string field)
        => r.TryReadLittleEndian(out short v) ? unchecked((ushort)v) : throw ProtocolV2FrameParser.Violation($"Truncated {field}.");
    private static int ReadInt32(ref SequenceReader<byte> r, string field)
        => r.TryReadLittleEndian(out int v) ? v : throw ProtocolV2FrameParser.Violation($"Truncated {field}.");
    private static long ReadInt64(ref SequenceReader<byte> r, string field)
        => r.TryReadLittleEndian(out long v) ? v : throw ProtocolV2FrameParser.Violation($"Truncated {field}.");
    private static ulong ReadUInt64(ref SequenceReader<byte> r, string field)
        => r.TryReadLittleEndian(out long v) ? unchecked((ulong)v) : throw ProtocolV2FrameParser.Violation($"Truncated {field}.");
}
