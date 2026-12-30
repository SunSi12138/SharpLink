namespace SharpLink.Runtime;

// Bind and retirement control retain a contract-level receipt. Only the server-issued
// per-method route handle travels on ordinary v3 requests.
internal readonly record struct VersionSessionAuthority(Guid Server, Guid RegistryEpoch, Guid PhysicalSession);
internal readonly record struct VersionTarget(Guid Registration, long Publication);
internal readonly record struct ContractBind(long Contract, RpcHash128 Hash, VersionTarget Expected)
{
    internal HandshakeMethod[]? Methods { get; init; }
    internal bool RequireRegisteredFingerprint { get; init; }
}
internal enum ContractBindStatus : long { Bound, Missing, Incompatible, Superseded, Full, Unavailable }
internal readonly record struct RpcMethodRoute(long MethodId, RpcRouteId RouteId);
internal readonly record struct ContractBindAck(
    ContractBindStatus Status, long Contract, RpcHash128 Hash, VersionSessionAuthority Authority,
    long BindingId, VersionTarget Target, RpcMethodRoute[]? Routes = null);

internal static partial class ContractBindingWire
{
    internal const ushort Minor = ProtocolV3Constants.MinorVersion;
    internal const ProtocolV2FrameType Bind = (ProtocolV2FrameType)244;
    internal const ProtocolV2FrameType BindAck = (ProtocolV2FrameType)245;
    internal const ProtocolV2FrameType Release = (ProtocolV2FrameType)246;
    internal const ProtocolV2FrameType Invalidated = (ProtocolV2FrameType)247;
    internal const ProtocolV2FrameType OneWayInputRequest = (ProtocolV2FrameType)249;
    internal const int BindingLimit = 1024;
    internal const int OneWayInputLimit = 127;
    internal const int BindBytes = 48;
    internal const int AckBytes = 116;
    internal const int MethodRouteBytes = 16;
    internal const int MaxMethodRoutes = 65_536;

    internal static bool IsBindingFrame(ProtocolV2FrameType type) =>
        type is Bind or BindAck or Release or Invalidated or Coordination or InventoryQuery or InventoryReply
            or TargetDeclaration or TargetDeclarationReply;

    internal static bool IsRequestFrame(ProtocolV2FrameType type) =>
        type is ProtocolV2FrameType.Request or OneWayInputRequest;

    internal static int ReadOneWayInputCount(ReadOnlySequence<byte> payload)
    {
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryRead(out var count) || count is 0 or > OneWayInputLimit)
            throw Invalid("Private OneWay input stream count is outside its bound.");
        return count;
    }

    internal static void ValidateLength(ProtocolV2FrameType type, int size)
    {
        var valid = type switch
        {
            Bind => IsColdBindLength(size),
            BindAck => size is >= AckBytes and <= AckBytes + MethodRouteBytes * MaxMethodRoutes &&
                (size - AckBytes) % MethodRouteBytes == 0,
            Coordination => size == CoordinationBytes,
            InventoryQuery => size is 0 or InventoryAuthorityBytes or SchemaQueryBytes,
            InventoryReply => IsInventoryLength(size) || IsSchemaReplyLength(size),
            TargetDeclaration => size == TargetDeclarationBytes,
            TargetDeclarationReply => size == TargetDeclarationReplyBytes,
            Invalidated => size is >= sizeof(long) and <= BindingLimit * sizeof(long) &&
                size % sizeof(long) == 0,
            _ => size == sizeof(long)
        };
        if (!valid)
            throw Invalid("Incorrect private Bind frame length.");
    }

    internal static bool IsBindingId(long token) =>
        (ulong)token >> 32 != 0 && (uint)token is > 0 and <= BindingLimit;

    internal static int SlotIndex(long token) => unchecked((int)(uint)token - 1);
    internal static uint Incarnation(long token) => (uint)((ulong)token >> 32);
    internal static long BindingId(int index, uint incarnation) =>
        unchecked((long)(((ulong)incarnation << 32) | (uint)(index + 1)));

    internal static int ReadInvalidated(ReadOnlySequence<byte> payload, Span<long> tokens)
    {
        ValidateLength(Invalidated, checked((int)payload.Length));
        var count = (int)payload.Length / sizeof(long);
        var reader = new SequenceReader<byte>(payload);
        Span<ulong> seen = stackalloc ulong[BindingLimit / 64];
        seen.Clear();
        for (var i = 0; i < count; i++)
        {
            if (!reader.TryReadLittleEndian(out long token) || !IsBindingId(token))
                throw Invalid("Invalid private retirement identity.");
            var index = SlotIndex(token);
            var slot = 1UL << (index & 63);
            if ((seen[index >> 6] & slot) != 0)
                throw Invalid("Duplicate slot in private retirement batch.");
            seen[index >> 6] |= slot;
            tokens[i] = token;
        }
        return count;
    }

    internal static void WriteInvalidated(IBufferWriter<byte> writer, ReadOnlySpan<long> tokens)
    {
        var size = tokens.Length * sizeof(long);
        ValidateLength(Invalidated, size);
        var bytes = writer.GetSpan(size)[..size];
        foreach (var token in tokens)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes, token);
            bytes = bytes[sizeof(long)..];
        }
        writer.Advance(size);
    }

    internal static long ReadRelease(ReadOnlySequence<byte> payload)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        ReadFixed(payload, bytes);
        var token = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        if (!IsBindingId(token))
            throw Invalid("Invalid private Release binding identity.");
        return token;
    }

    internal static void WriteRelease(IBufferWriter<byte> writer, long token)
    {
        if (!IsBindingId(token))
            throw Invalid("Invalid private Release binding identity.");
        BinaryPrimitives.WriteInt64LittleEndian(writer.GetSpan(sizeof(long)), token);
        writer.Advance(sizeof(long));
    }

    // Cold fixed-size Bind only. Guid.NewGuid never issues this UUID variant.
    // A legacy listener treats it as an unreachable exact registration and fails closed.
    private static readonly VersionTarget RegisteredFingerprintOnly = new(Guid.AllBitsSet, long.MaxValue);

    internal static void WriteBind(IBufferWriter<byte> output, in ContractBind bind)
    {
        ValidateContract(bind.Contract, bind.Hash);
        ValidateTarget(bind.Expected);
        if (bind.RequireRegisteredFingerprint && (bind.Expected != default || bind.Methods is { Length: > 0 }))
            throw Invalid("A registered fingerprint requires a fixed Bind without an exact registration.");
        var bytes = output.GetSpan(BindBytes)[..BindBytes];
        WriteContract(bytes, bind.Contract, bind.Hash);
        WriteTarget(bytes[24..], bind.RequireRegisteredFingerprint ? RegisteredFingerprintOnly : bind.Expected);
        output.Advance(BindBytes);
        if (bind.Methods is { Length: > 0 } methods)
            WriteMethodSignatures(output, methods);
    }

    internal static ContractBind ReadBind(ReadOnlySequence<byte> input)
    {
        if (!IsColdBindLength(input.Length))
            throw Invalid("Invalid Bind signature list length.");
        Span<byte> bytes = stackalloc byte[BindBytes];
        ReadFixed(input.Slice(0, BindBytes), bytes);
        var (cid, hash) = ReadContract(bytes);
        var expected = ReadTarget(bytes[24..], allowRegisteredFingerprint: input.Length == BindBytes);
        if (expected == RegisteredFingerprintOnly)
            return new(cid, hash, default) { RequireRegisteredFingerprint = true };
        return new(cid, hash, expected) { Methods = ReadMethodSignatures(input.Slice(BindBytes)) };
    }

    internal static void WriteAck(IBufferWriter<byte> output, in ContractBindAck ack)
    {
        ValidateAck(ack);
        var bytes = output.GetSpan(AckBytes)[..AckBytes];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, (long)ack.Status);
        WriteContract(bytes[8..], ack.Contract, ack.Hash);
        _ = ack.Authority.Server.TryWriteBytes(bytes[32..48]);
        _ = ack.Authority.RegistryEpoch.TryWriteBytes(bytes[48..64]);
        _ = ack.Authority.PhysicalSession.TryWriteBytes(bytes[64..80]);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[80..], ack.BindingId);
        WriteTarget(bytes[88..], ack.Target);
        var routes = ack.Routes.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(bytes[112..], routes.Length);
        output.Advance(AckBytes);
        foreach (var route in routes)
        {
            var entry = output.GetSpan(MethodRouteBytes);
            BinaryPrimitives.WriteInt64LittleEndian(entry, route.MethodId);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], route.RouteId.RawValue);
            output.Advance(MethodRouteBytes);
        }
    }

    internal static ContractBindAck ReadAck(ReadOnlySequence<byte> input)
    {
        var ack = ReadAck(ref input);
        if (!input.IsEmpty)
            throw Invalid("Unexpected trailing bytes after BindAck.");
        return ack;
    }

    internal static ContractBindAck ReadAck(ref ReadOnlySequence<byte> input, int maxRoutes = MaxMethodRoutes)
    {
        if (input.Length < AckBytes)
            throw Invalid("Truncated BindAck.");
        Span<byte> bytes = stackalloc byte[AckBytes];
        input.Slice(0, AckBytes).CopyTo(bytes);
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes[112..]);
        if (count is < 0 or > MaxMethodRoutes || count > maxRoutes ||
            input.Length < AckBytes + count * MethodRouteBytes)
            throw Invalid("Invalid BindAck route count.");
        var reader = new SequenceReader<byte>(input.Slice(AckBytes));
        RpcMethodRoute[]? routes = null;
        if (count > 0)
        {
            routes = new RpcMethodRoute[count];
            var methods = new BindingIdentitySet<long>();
            var slots = new BindingIdentitySet<uint>();
            for (var i = 0; i < count; i++)
            {
                if (!reader.TryReadLittleEndian(out long method) || !reader.TryReadLittleEndian(out long raw))
                    throw Invalid("Truncated method route.");
                var route = RpcRouteId.FromRaw(unchecked((ulong)raw));
                if (!route.IsValid || !methods.Add(method) || !slots.Add(route.SlotIndex))
                    throw Invalid("Invalid or duplicate method route.");
                routes[i] = new(method, route);
            }
        }
        var (cid, hash) = ReadContract(bytes[8..]);
        var ack = new ContractBindAck((ContractBindStatus)BinaryPrimitives.ReadInt64LittleEndian(bytes),
            cid, hash, new(new Guid(bytes[32..48]), new Guid(bytes[48..64]), new Guid(bytes[64..80])),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[80..]), ReadTarget(bytes[88..]), routes);
        ValidateAck(ack);
        input = reader.UnreadSequence;
        return ack;
    }

    private static void ValidateAck(in ContractBindAck ack)
    {
        ValidateContract(ack.Contract, ack.Hash);
        ValidateTarget(ack.Target);
        if (ack.Authority.Server == Guid.Empty || ack.Authority.RegistryEpoch == Guid.Empty ||
            ack.Authority.PhysicalSession == Guid.Empty ||
            ack.Status is < ContractBindStatus.Bound or > ContractBindStatus.Unavailable)
            throw Invalid("Invalid private Bind acknowledgement identity.");
        if (ack.Status == ContractBindStatus.Bound
            ? !IsBindingId(ack.BindingId) || ack.Target == default || ack.Routes is { Length: > MaxMethodRoutes }
            : ack.BindingId != 0 || ack.Target != default || ack.Routes is { Length: > 0 })
            throw Invalid("Invalid private Bind acknowledgement result.");
    }

    private static (long Contract, RpcHash128 Hash) ReadContract(ReadOnlySpan<byte> bytes)
    {
        var cid = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        var hash = new RpcHash128(BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]));
        ValidateContract(cid, hash);
        return (cid, hash);
    }

    private static void WriteContract(Span<byte> bytes, long cid, RpcHash128 hash)
    {
        BinaryPrimitives.WriteInt64LittleEndian(bytes, cid);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], hash.High);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[16..], hash.Low);
    }

    private static void ValidateContract(long cid, RpcHash128 hash)
    {
        if (cid == 0 || hash.IsEmpty)
            throw Invalid("A private Bind requires a nonempty contract identity.");
    }

    private static void WriteTarget(Span<byte> bytes, VersionTarget target)
    {
        _ = target.Registration.TryWriteBytes(bytes[..16]);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[16..], target.Publication);
    }

    private static VersionTarget ReadTarget(ReadOnlySpan<byte> bytes, bool allowRegisteredFingerprint = false)
    {
        var target = new VersionTarget(new Guid(bytes[..16]), BinaryPrimitives.ReadInt64LittleEndian(bytes[16..]));
        if (!allowRegisteredFingerprint || target != RegisteredFingerprintOnly)
            ValidateTarget(target);
        return target;
    }

    private static void ValidateTarget(VersionTarget target)
    {
        if (target == RegisteredFingerprintOnly || target != default && (target.Registration == Guid.Empty || target.Publication <= 0))
            throw Invalid("Invalid exact registration in private Bind.");
    }

    private static void ReadFixed(ReadOnlySequence<byte> source, Span<byte> bytes)
    {
        if (source.Length != bytes.Length)
            throw Invalid("Incorrect private Bind payload length.");
        source.CopyTo(bytes);
    }

    private static SharpLinkException Invalid(string message) => ProtocolV2FrameParser.Violation(message);
}
