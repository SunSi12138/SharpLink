namespace SharpLink.Runtime;

internal readonly record struct HandshakeMethod(long MethodId, ulong SignatureHash);

internal readonly record struct HandshakeBinding(ContractBind Bind, HandshakeMethod[] Methods, bool Required)
{
    internal int RequestBytes => ContractBindingWire.BindBytes + 3 + Methods.Length * 16;
    internal int ResponseBytes => ContractBindingWire.AckBytes + Methods.Length * ContractBindingWire.MethodRouteBytes;

    internal void Verify(in ContractBindAck ack)
    {
        if (ack.Contract != Bind.Contract || ack.Hash != Bind.Hash)
            throw ProtocolV2FrameParser.Violation("Handshake result did not match its requested contract.");
        if (ack.Status != ContractBindStatus.Bound)
        {
            if (Required)
                throw RequiredFailure(ack.Status);
            return;
        }

        var routes = ack.Routes.AsSpan();
        if (routes.Length != Methods.Length)
            throw ProtocolV2FrameParser.Violation("Handshake method count does not match the declaration.");
        var ids = new BindingIdentitySet<long>();
        foreach (var route in routes)
            if (!ids.Add(route.MethodId))
                throw ProtocolV2FrameParser.Violation("Duplicate handshake method route.");
        foreach (var method in Methods)
            if (!ids.Contains(method.MethodId))
                throw ProtocolV2FrameParser.Violation("Handshake selected a different method.");
    }

    internal SharpLinkException RequiredFailure(ContractBindStatus status) =>
        new(SharpLinkErrorCode.FailedPrecondition, $"Required RPC contract {Bind.Contract} could not bind ({status}).");
}

// The extension follows the length-delimited authentication payload. Omit it
// entirely when neither side of the dialer has anything to declare. Requests
// and responses reuse the exact Bind and BindAck encodings of the ready phase.
internal readonly record struct HandshakeOffer(
    ReadOnlyMemory<HandshakeBinding> Desired,
    ReadOnlyMemory<ContractBind> Exposed)
{
    internal const int PrefixBytes = 2 * sizeof(ushort);

    internal void Write(IBufferWriter<byte> writer, int limit)
    {
        if (Desired.IsEmpty && Exposed.IsEmpty)
            return;
        if (Desired.Length + Exposed.Length > limit)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Too many handshake contracts.");
        WriteCount(writer, Desired.Length);
        WriteCount(writer, Exposed.Length);
        var remaining = limit;
        foreach (var entry in Desired.Span)
        {
            if (entry.Methods.Length > remaining)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Too many handshake methods.");
            remaining -= entry.Methods.Length;
            WriteContract(writer, entry.Bind);
            writer.GetSpan(1)[0] = entry.Required ? (byte)1 : (byte)0;
            writer.Advance(1);
            WriteCount(writer, entry.Methods.Length);
            foreach (var method in entry.Methods)
            {
                var bytes = writer.GetSpan(16);
                BinaryPrimitives.WriteInt64LittleEndian(bytes, method.MethodId);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], method.SignatureHash);
                writer.Advance(16);
            }
        }
        foreach (var service in Exposed.Span)
            WriteContract(writer, service);
    }

    private static void WriteContract(IBufferWriter<byte> writer, in ContractBind bind)
    {
        if (bind.RequireRegisteredFingerprint)
            throw ProtocolV2FrameParser.Violation("A handshake cannot request a strict cold Bind.");
        ContractBindingWire.WriteBind(writer, bind);
    }

    internal static HandshakeOffer Read(ReadOnlySequence<byte> bytes, int limit)
    {
        if (bytes.IsEmpty)
            return default;
        var reader = new SequenceReader<byte>(bytes);
        var count = ReadCount(ref reader);
        var exposedCount = ReadCount(ref reader);
        if (count + exposedCount == 0 || count + exposedCount > limit ||
            reader.Remaining < count * (ContractBindingWire.BindBytes + 3) + exposedCount * ContractBindingWire.BindBytes)
            throw ProtocolV2FrameParser.Violation("Invalid handshake contract count.");

        var desired = new HandshakeBinding[count];
        var contracts = new BindingIdentitySet<long>();
        var methods = new BindingIdentitySet<long>();
        var remaining = limit;
        for (var i = 0; i < desired.Length; i++)
        {
            var bind = ReadContract(ref reader, ref contracts);
            if (!reader.TryRead(out var required) || required > 1)
                throw ProtocolV2FrameParser.Violation("Invalid required-contract flag.");
            var methodCount = ReadCount(ref reader);
            if (methodCount > remaining || reader.Remaining < methodCount * 16)
                throw ProtocolV2FrameParser.Violation("Invalid handshake method count.");
            remaining -= methodCount;
            var signatures = new HandshakeMethod[methodCount];
            methods.Clear();
            for (var j = 0; j < signatures.Length; j++)
            {
                if (!reader.TryReadLittleEndian(out long method) || !reader.TryReadLittleEndian(out long hash) ||
                    method == 0 || !methods.Add(method))
                    throw ProtocolV2FrameParser.Violation("Invalid or duplicate handshake method.");
                signatures[j] = new(method, unchecked((ulong)hash));
            }
            desired[i] = new(bind, signatures, required != 0);
        }

        contracts.Clear();
        var exposed = new ContractBind[exposedCount];
        for (var i = 0; i < exposed.Length; i++)
            exposed[i] = ReadContract(ref reader, ref contracts);
        if (!reader.End)
            throw ProtocolV2FrameParser.Violation("Trailing handshake contract bytes.");
        return new(desired, exposed);
    }

    internal static void WriteResults(IBufferWriter<byte> writer, ReadOnlySpan<ContractBindAck> bindings)
    {
        if (bindings.IsEmpty)
            return;
        WriteCount(writer, bindings.Length);
        foreach (var ack in bindings)
            ContractBindingWire.WriteAck(writer, ack);
    }

    internal static ContractBindAck[] ReadResults(ReadOnlySequence<byte> bytes, int limit)
    {
        if (bytes.IsEmpty)
            return [];
        var reader = new SequenceReader<byte>(bytes);
        var count = ReadCount(ref reader);
        if (count == 0 || count > limit || reader.Remaining < count * ContractBindingWire.AckBytes ||
            reader.Remaining > count * ContractBindingWire.AckBytes + (long)limit * ContractBindingWire.MethodRouteBytes)
            throw ProtocolV2FrameParser.Violation("Invalid handshake binding result count or size.");

        var results = new ContractBindAck[count];
        var contracts = new BindingIdentitySet<long>();
        var slots = new BindingIdentitySet<int>();
        var routeSlots = new BindingIdentitySet<uint>();
        bytes = reader.UnreadSequence;
        for (var i = 0; i < results.Length; i++)
        {
            var ack = ContractBindingWire.ReadAck(ref bytes, limit - routeSlots.Count);
            if (!contracts.Add(ack.Contract) || i > 0 && ack.Authority != results[0].Authority ||
                ack.Status == ContractBindStatus.Bound && !slots.Add(ContractBindingWire.SlotIndex(ack.BindingId)))
                throw ProtocolV2FrameParser.Violation("Inconsistent handshake binding identities.");
            if (ack.Routes is { } routes)
            {
                foreach (var route in routes)
                    if (!routeSlots.Add(route.RouteId.SlotIndex) || routeSlots.Count > limit)
                        throw ProtocolV2FrameParser.Violation("Invalid handshake method route allocation.");
            }
            results[i] = ack;
        }
        if (!bytes.IsEmpty)
            throw ProtocolV2FrameParser.Violation("Trailing handshake binding results.");
        return results;
    }

    private static ContractBind ReadContract(ref SequenceReader<byte> reader, ref BindingIdentitySet<long> contracts)
    {
        if (reader.Remaining < ContractBindingWire.BindBytes)
            throw ProtocolV2FrameParser.Violation("Truncated handshake contract.");
        var bind = ContractBindingWire.ReadBind(reader.UnreadSequence.Slice(0, ContractBindingWire.BindBytes));
        reader.Advance(ContractBindingWire.BindBytes);
        if (bind.Expected != default || bind.RequireRegisteredFingerprint || !contracts.Add(bind.Contract))
            throw ProtocolV2FrameParser.Violation("Invalid or duplicate handshake contract.");
        return bind;
    }

    private static ushort ReadCount(ref SequenceReader<byte> reader) =>
        reader.TryReadLittleEndian(out short value) ? unchecked((ushort)value) :
            throw ProtocolV2FrameParser.Violation("Truncated handshake count.");

    private static void WriteCount(IBufferWriter<byte> writer, int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(writer.GetSpan(sizeof(ushort)), checked((ushort)value));
        writer.Advance(sizeof(ushort));
    }
}
