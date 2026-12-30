using System.Buffers.Binary;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Protocol;

// The checked-in bytes were packed independently of the runtime. Each direction
// starts from a different part of the fixture so matching codec bugs cannot cancel.
public sealed class PortableFrameVectorTests
{
    private const string Resource = "SharpLink.UnitTests.Protocol.Vectors.frames-v3.json";
    private static readonly SharpLinkProtocolOptions Limits = new();

    [Test]
    public void RuntimeWritersProduceFrozenFrames()
    {
        foreach (var vector in LoadVectors())
        {
            using var writer = new PooledByteBufferWriter();
            Encode(writer, vector);
            if (!writer.WrittenSpan.SequenceEqual(vector.Bytes))
                throw new InvalidDataException($"{vector.Name} encoded as {Convert.ToHexString(writer.WrittenSpan)}.");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void RuntimeReadersDecodeFrozenFrames(bool oneByteSegments)
    {
        foreach (var vector in LoadVectors())
        {
            var source = oneByteSegments ? Segment.Split(vector.Bytes) : new ReadOnlySequence<byte>(vector.Bytes);
            var buffer = source;
            Check(ProtocolV3FrameParser.TryReadFrame(ref buffer, Limits, out var wire, out var body) &&
                  buffer.IsEmpty && body.Length == vector.PayloadLength &&
                  wire == new ProtocolV3FrameHeader(vector.Type, vector.Flags, vector.Priority, vector.Id),
                vector, "v3 frame header");

            buffer = source;
            Check(ProtocolV2FrameParser.TryReadFrame(ref buffer, Limits, out var header, out var payload) &&
                  buffer.IsEmpty && payload.Length == vector.PayloadLength &&
                  header == new ProtocolV2FrameHeader(vector.Type, vector.Flags, vector.Id),
                vector, "session frame header");
            Decode(vector, payload);
        }
    }

    [Test]
    public void RegisteredFingerprintMarkerIsOnlyValidInFixedColdBind()
    {
        var vector = LoadVectors().Single(v => v.Name == "bind-registered-fingerprint");
        var body = vector.Bytes[16..];
        var strict = ContractBindingWire.ReadBind(new ReadOnlySequence<byte>(body));
        var ordinary = strict with { RequireRegisteredFingerprint = false };
        var marker = new VersionTarget(new Guid(body.AsSpan(24, 16)), long.MaxValue);
        var method = new HandshakeMethod(1, 1);
        var writer = new ArrayBufferWriter<byte>();
        Reject(() => ContractBindingWire.WriteBind(writer, ordinary with { Expected = marker }));
        Reject(() => ContractBindingWire.WriteBind(writer, strict with { Expected = new(Guid.NewGuid(), 1) }));
        Reject(() => ContractBindingWire.WriteBind(writer, strict with { Methods = [method] }));
        var vectorBind = LoadVectors().Single(v => v.Name == "bind").Bytes[16..];
        body.CopyTo(vectorBind, 0);
        Reject(() => ContractBindingWire.ReadBind(new ReadOnlySequence<byte>(vectorBind)));

        var offer = new HandshakeOffer(default, new[] { strict });
        Reject(() => offer.Write(writer, 1));
        var handshake = new byte[4 + body.Length];
        handshake[2] = 1;
        body.CopyTo(handshake, 4);
        Reject(() => HandshakeOffer.Read(new ReadOnlySequence<byte>(handshake), 1));

        var receipt = LoadVectors().Single(v => v.Name == "bind-ack").Bytes[16..];
        var ack = ContractBindingWire.ReadAck(new ReadOnlySequence<byte>(receipt));
        Reject(() => ContractBindingWire.WriteAck(writer, ack with { Target = marker }));
        body.AsSpan(24).CopyTo(receipt.AsSpan(88));
        Reject(() => ContractBindingWire.ReadAck(new ReadOnlySequence<byte>(receipt)));

        WireVersionInventorySnapshot Inventory(VersionTarget target) => new(ack.Authority,
            ack.Authority.RegistryEpoch, 1, WireVersionInventoryStatus.Current, [new(ack.Contract, ack.Hash, target)]);
        Reject(() => ContractBindingWire.WriteInventory(writer, Inventory(marker)));
        var inventory = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteInventory(inventory, Inventory(ack.Target));
        var invalid = inventory.WrittenSpan.ToArray();
        body.AsSpan(24).CopyTo(invalid.AsSpan(invalid.Length - 24));
        Reject(() => ContractBindingWire.ReadInventory(new ReadOnlySequence<byte>(invalid)));

        static void Reject(Action operation)
        {
            try { operation(); }
            catch (SharpLinkProtocolViolationException) { return; }
            throw new InvalidDataException("Accepted a reserved schema marker outside a fixed cold Bind.");
        }
    }

    private static IEnumerable<Vector> LoadVectors()
    {
        using var input = typeof(PortableFrameVectorTests).Assembly.GetManifestResourceStream(Resource)
            ?? throw new FileNotFoundException(Resource);
        using var document = JsonDocument.Parse(input);
        var root = document.RootElement;
        if (Text(root, "format") != "sharplink.portable.frames.v3" || Int(root, "protocolVersion") != 3)
            throw new InvalidDataException("Unexpected frame vector format.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root.GetProperty("vectors").EnumerateArray())
        {
            var vector = new Vector(Text(item, "name"), (ProtocolV2FrameType)item.GetProperty("type").GetByte(),
                (ProtocolV2FrameFlags)item.GetProperty("flags").GetByte(),
                (RpcFramePriority)item.GetProperty("priority").GetByte(), Unsigned(item, "requestId"),
                Int(item, "payloadLength"), item.GetProperty("payload"), Convert.FromHexString(Text(item, "hex")));
            Check(names.Add(vector.Name) && vector.Bytes.Length == 16 + vector.PayloadLength,
                vector, "unique name and envelope size");
            yield return vector;
        }
        if (names.Count != 19)
            throw new InvalidDataException($"Expected 19 frozen v3 frame vectors, found {names.Count}.");
    }

    private static void Encode(PooledByteBufferWriter writer, Vector vector)
    {
        var p = vector.Payload;
        switch (vector.Type)
        {
            case ProtocolV2FrameType.Request:
            case ProtocolV2FrameType.Response when (vector.Flags & ProtocolV2FrameFlags.Error) == 0:
                var body = new ArrayBufferWriter<byte>();
                Int32Codec.Instance.Serialize(Int(p, "int32"), body);
                if (vector.Type == ProtocolV2FrameType.Request)
                {
                    ProtocolV3FrameWriter.WriteRequestFrame(writer, vector.Id, Route(p), body.WrittenSpan,
                        ProtocolV2FrameFlags.HasReturn | (vector.Flags & ProtocolV2FrameFlags.Cancellable),
                        timeBudgetTicks: p.TryGetProperty("timeBudgetTicks", out _) ? Signed(p, "timeBudgetTicks") : null,
                        metadata: Metadata(p));
                }
                else
                {
                    ProtocolV3FrameWriter.WriteResponseFrame(writer, vector.Id, body.WrittenSpan,
                        responseMetadata: Metadata(p));
                }
                return;
            case ProtocolV2FrameType.StreamComplete:
                ProtocolV3FrameWriter.WriteStreamCompleteFrame(writer, vector.Id, StreamId(p), Metadata(p));
                return;
        }

        using var packet = writer.BeginPacketScope(vector.Type, vector.Flags, vector.Id);
        switch (vector.Type)
        {
            case ProtocolV2FrameType.HandshakeRequest:
                ProtocolV2PayloadCodec.WriteHandshakeRequest(writer, Request(p), Limits);
                Offer(p).Write(writer, Limits.MaxHandshakeBindEntries);
                break;
            case ProtocolV2FrameType.HandshakeResponse:
                ProtocolV2PayloadCodec.WriteHandshakeResponse(writer, Response(p));
                HandshakeOffer.WriteResults(writer, Bindings(p));
                break;
            case ProtocolV2FrameType.ContractManifest:
                ProtocolV2ContractManifestCodec.Write(writer, Manifest(p), Limits);
                break;
            case ContractBindingWire.Bind:
                ContractBindingWire.WriteBind(writer, Bind(p));
                break;
            case ContractBindingWire.BindAck:
                ContractBindingWire.WriteAck(writer, Ack(p));
                break;
            case ContractBindingWire.Release:
                ContractBindingWire.WriteRelease(writer, Signed(p, "bindingId"));
                break;
            case ProtocolV2FrameType.StreamData:
                BinaryPrimitives.WriteUInt16LittleEndian(writer.GetSpan(sizeof(ushort)), StreamId(p));
                writer.Advance(sizeof(ushort));
                Int32Codec.Instance.Serialize(Int(p, "int32"), writer);
                break;
            case ProtocolV2FrameType.WindowUpdate:
                ProtocolV2PayloadCodec.WriteWindowUpdate(writer, Update(p));
                break;
            case ProtocolV2FrameType.Cancel:
                ProtocolV2PayloadCodec.WriteCancelReason(writer, Reason(p));
                break;
            case ProtocolV2FrameType.HealthCheck:
                break;
            case ProtocolV2FrameType.GoAway:
            case ProtocolV2FrameType.Response:
                if (vector.Type == ProtocolV2FrameType.GoAway)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(writer.GetSpan(sizeof(ulong)),
                        Unsigned(p, "lastAcceptedRequestId"));
                    writer.Advance(sizeof(ulong));
                }
                var error = Error(p);
                ProtocolV2PayloadCodec.WriteError(writer, error.Code, error.DetailCode, error.Message,
                    Limits.MaxErrorMessageBytes, out var truncated);
                Check(!truncated, vector, "error message");
                break;
            default:
                throw new InvalidDataException(vector.Name);
        }
    }

    private static void Decode(Vector vector, ReadOnlySequence<byte> payload)
    {
        var p = vector.Payload;
        switch (vector.Type)
        {
            case ProtocolV2FrameType.HandshakeRequest:
                var request = ProtocolV2PayloadCodec.ReadHandshakeRequest(payload, Limits, out var offer);
                var expected = Request(p);
                const ProtocolV2Capabilities offered = ProtocolV2Capabilities.Metadata |
                    ProtocolV2Capabilities.FlowControl | ProtocolV2Capabilities.HealthCheck |
                    ProtocolV2Capabilities.CancellationReason | ProtocolV2Capabilities.ContractManifest;
                Check(request.SupportedCapabilities == offered &&
                      request.RequiredCapabilities == ProtocolV2Capabilities.ContractManifest &&
                      request.AuthenticationPayload.Span.SequenceEqual(expected.AuthenticationPayload.Span) &&
                      request.CompressionProfiles.Span.SequenceEqual(expected.CompressionProfiles.Span) &&
                      (request with { AuthenticationPayload = default, CompressionProfiles = default }) ==
                      (expected with { AuthenticationPayload = default, CompressionProfiles = default }),
                    vector, "handshake offer");
                var desired = Offer(p);
                Check(offer.Desired.Length == desired.Desired.Length && offer.Exposed.IsEmpty &&
                      desired.Exposed.IsEmpty, vector, "contract counts");
                for (var i = 0; i < offer.Desired.Length; i++)
                {
                    var actual = offer.Desired.Span[i];
                    var declaration = desired.Desired.Span[i];
                    Check(actual.Bind == declaration.Bind && actual.Required == declaration.Required &&
                          actual.Methods.SequenceEqual(declaration.Methods), vector, "offered binding");
                }
                break;
            case ProtocolV2FrameType.HandshakeResponse:
                var response = ProtocolV2PayloadCodec.ReadHandshakeResponse(payload, Limits, out var results);
                var bindings = Bindings(p);
                Check(response == Response(p) && results.Length == bindings.Length, vector, "negotiated handshake");
                for (var i = 0; i < bindings.Length; i++)
                    CheckAck(vector, results[i], bindings[i]);
                break;
            case ProtocolV2FrameType.ContractManifest:
                var manifest = ProtocolV2ContractManifestCodec.Read(payload, Limits);
                var reference = Manifest(p);
                Check(manifest.Generation == reference.Generation &&
                      manifest.OrderedContracts.SequenceEqual(reference.OrderedContracts), vector, "contract manifest");
                break;
            case ContractBindingWire.Bind:
                var bind = ContractBindingWire.ReadBind(payload);
                var contract = Bind(p);
                Check((bind with { Methods = null }) == (contract with { Methods = null }) &&
                      bind.Methods.AsSpan().SequenceEqual(contract.Methods.AsSpan()), vector, "bind declaration");
                break;
            case ContractBindingWire.BindAck:
                CheckAck(vector, ContractBindingWire.ReadAck(payload), Ack(p));
                break;
            case ContractBindingWire.Release:
                Check(ContractBindingWire.ReadRelease(payload) == Signed(p, "bindingId"), vector, "released binding");
                break;
            case ProtocolV2FrameType.Request:
                Check(ProtocolV3FrameParser.TryReadRouteId(ref payload, out var route) &&
                      route.SlotIndex == p.GetProperty("slotIndex").GetUInt32() &&
                      route.Generation == Unsigned(p, "generation"), vector, "route handle");
                if ((vector.Flags & ProtocolV2FrameFlags.HasTimeBudget) != 0)
                {
                    var reader = new SequenceReader<byte>(payload);
                    Check(reader.TryReadLittleEndian(out long ticks) && ticks == Signed(p, "timeBudgetTicks"),
                        vector, "time budget");
                    payload = reader.UnreadSequence;
                }
                CheckMetadata(vector, ref payload);
                Check(Int32Codec.Instance.Deserialize(payload) == Int(p, "int32"), vector, "request arguments");
                break;
            case ProtocolV2FrameType.Response when (vector.Flags & ProtocolV2FrameFlags.Error) == 0:
                CheckMetadata(vector, ref payload);
                Check(Int32Codec.Instance.Deserialize(payload) == Int(p, "int32"), vector, "response value");
                break;
            case ProtocolV2FrameType.StreamData:
            case ProtocolV2FrameType.StreamComplete:
                var stream = new SequenceReader<byte>(payload);
                Check(stream.TryReadLittleEndian(out short id) && unchecked((ushort)id) == StreamId(p),
                    vector, "stream ID");
                payload = stream.UnreadSequence;
                if (vector.Type == ProtocolV2FrameType.StreamData)
                    Check(Int32Codec.Instance.Deserialize(payload) == Int(p, "int32"), vector, "stream value");
                else
                {
                    CheckMetadata(vector, ref payload);
                    Check(payload.IsEmpty, vector, "end of stream");
                }
                break;
            case ProtocolV2FrameType.WindowUpdate:
                Check(ProtocolV2PayloadCodec.ReadWindowUpdate(payload) == Update(p), vector, "window credit");
                break;
            case ProtocolV2FrameType.Cancel:
                Check(ProtocolV2PayloadCodec.ReadCancelReason(payload) == Reason(p), vector, "cancel reason");
                break;
            case ProtocolV2FrameType.HealthCheck:
                Check(payload.IsEmpty, vector, "health check");
                break;
            case ProtocolV2FrameType.GoAway:
            case ProtocolV2FrameType.Response:
                if (vector.Type == ProtocolV2FrameType.GoAway)
                {
                    var reader = new SequenceReader<byte>(payload);
                    Check(reader.TryReadLittleEndian(out long cutoff) &&
                          unchecked((ulong)cutoff) == Unsigned(p, "lastAcceptedRequestId"), vector, "drain cutoff");
                    payload = reader.UnreadSequence;
                }
                Check(ProtocolV2PayloadCodec.ReadError(payload, vector.Flags, Limits.MaxErrorMessageBytes) == Error(p),
                    vector, "binary error");
                break;
            default:
                throw new InvalidDataException(vector.Name);
        }
    }

    private static ProtocolV2HandshakeRequest Request(JsonElement p)
        => new(p.GetProperty("minorVersion").GetUInt16(),
            (ProtocolV2Capabilities)Unsigned(p, "supportedCapabilities"),
            (ProtocolV2Capabilities)Unsigned(p, "requiredCapabilities"),
            Int(p, "maxFramePayloadBytes"), Int(p, "streamReceiveWindowBytes"), Int(p, "connectionReceiveWindowBytes"),
            Convert.FromHexString(Text(p, "authenticationHex")),
            p.GetProperty("compressionProfiles").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            Unsigned(p, "responseCompressionPreferenceGeneration"), p.GetProperty("allowResponseCompression").GetBoolean());

    private static ProtocolV2HandshakeResponse Response(JsonElement p)
        => new(p.GetProperty("minorVersion").GetUInt16(),
            (ProtocolV2Capabilities)Unsigned(p, "negotiatedCapabilities"),
            Int(p, "maxFramePayloadBytes"), Int(p, "streamReceiveWindowBytes"), Int(p, "connectionReceiveWindowBytes"),
            p.GetProperty("compressionProfile").GetString());

    private static HandshakeOffer Offer(JsonElement p)
        => new(p.GetProperty("desired").EnumerateArray().Select(x => new HandshakeBinding(
                new ContractBind(Signed(x, "contractId"), Hash(x), default), Methods(x),
                x.GetProperty("required").GetBoolean())).ToArray(),
            p.GetProperty("exposed").EnumerateArray().Select(Bind).ToArray());

    private static ProtocolV2ContractManifest Manifest(JsonElement p)
        => new(Signed(p, "generation"), p.GetProperty("contracts").EnumerateArray()
            .Select(x => new KeyValuePair<long, RpcHash128>(Signed(x, "contractId"), Hash(x))));

    private static ContractBind Bind(JsonElement p)
        => p.TryGetProperty("requireRegisteredFingerprint", out var strict) && strict.GetBoolean()
            ? new(Signed(p, "contractId"), Hash(p), default) { RequireRegisteredFingerprint = true }
            : new(Signed(p, "contractId"), Hash(p), Target(p)) { Methods = Methods(p) };

    private static HandshakeMethod[] Methods(JsonElement p)
        => p.GetProperty("methods").EnumerateArray()
            .Select(x => new HandshakeMethod(Signed(x, "methodId"), Unsigned(x, "signatureHash"))).ToArray();

    private static ContractBindAck[] Bindings(JsonElement p)
        => p.GetProperty("bindings").EnumerateArray().Select(Ack).ToArray();

    private static ContractBindAck Ack(JsonElement p)
        => new((ContractBindStatus)Int(p, "status"), Signed(p, "contractId"), Hash(p),
            new VersionSessionAuthority(p.GetProperty("server").GetGuid(), p.GetProperty("registryEpoch").GetGuid(),
                p.GetProperty("physicalSession").GetGuid()),
            Signed(p, "bindingId"), Target(p), p.GetProperty("routes").EnumerateArray()
                .Select(x => new RpcMethodRoute(Signed(x, "methodId"), Route(x))).ToArray());

    private static void CheckAck(Vector vector, ContractBindAck actual, ContractBindAck expected)
        => Check((actual with { Routes = null }) == (expected with { Routes = null }) &&
                 actual.Routes.AsSpan().SequenceEqual(expected.Routes.AsSpan()), vector, "bound method routes");

    private static RpcHash128 Hash(JsonElement p) => new(Unsigned(p, "hashHigh"), Unsigned(p, "hashLow"));
    private static VersionTarget Target(JsonElement p)
        => new(p.GetProperty("registration").GetGuid(), Signed(p, "publication"));
    private static RpcRouteId Route(JsonElement p)
        => RpcRouteId.Pack(p.GetProperty("slotIndex").GetUInt32(), Unsigned(p, "generation"));
    private static ushort StreamId(JsonElement p) => p.GetProperty("streamId").GetUInt16();
    private static ProtocolV2WindowUpdate Update(JsonElement p) => new(StreamId(p), p.GetProperty("credit").GetUInt32());
    private static ProtocolV2CancelReason Reason(JsonElement p)
        => (ProtocolV2CancelReason)p.GetProperty("reason").GetByte();
    private static ProtocolV2Error Error(JsonElement p)
        => new((SharpLinkErrorCode)Int(p, "code"), p.GetProperty("detailCode").GetUInt16(), Text(p, "message"), false);

    private static SharpLinkMetadata? Metadata(JsonElement p)
        => p.TryGetProperty("metadata", out var entries)
            ? new SharpLinkMetadata(entries.EnumerateArray()
                .Select(x => new KeyValuePair<string, string>(Text(x, "key"), Text(x, "value"))).ToArray())
            : null;

    private static void CheckMetadata(Vector vector, ref ReadOnlySequence<byte> payload)
    {
        var actual = ProtocolV3FrameParser.ReadOptionalMetadata(ref payload, vector.Flags, Limits.MaxMetadataBytes);
        var expected = Metadata(vector.Payload);
        Check(expected is null ? actual is null : actual is not null && actual.SequenceEqual(expected),
            vector, "ordered metadata");
    }

    private static string Text(JsonElement p, string key) => p.GetProperty(key).GetString()!;
    private static int Int(JsonElement p, string key) => p.GetProperty(key).GetInt32();
    private static long Signed(JsonElement p, string key) => long.Parse(Text(p, key), CultureInfo.InvariantCulture);
    private static ulong Unsigned(JsonElement p, string key) => ulong.Parse(Text(p, key), CultureInfo.InvariantCulture);

    private static void Check(bool valid, Vector vector, string field)
    {
        if (!valid)
            throw new InvalidDataException($"Frame vector {vector.Name} disagrees with the runtime for {field}.");
    }

    private readonly record struct Vector(string Name, ProtocolV2FrameType Type, ProtocolV2FrameFlags Flags,
        RpcFramePriority Priority, ulong Id, int PayloadLength, JsonElement Payload, byte[] Bytes);

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal static ReadOnlySequence<byte> Split(byte[] bytes)
        {
            var first = new Segment { Memory = bytes.AsMemory(0, 1) };
            var last = first;
            for (var i = 1; i < bytes.Length; i++)
            {
                var next = new Segment { Memory = bytes.AsMemory(i, 1), RunningIndex = i };
                last.Next = next;
                last = next;
            }
            return new ReadOnlySequence<byte>(first, 0, last, 1);
        }
    }
}
