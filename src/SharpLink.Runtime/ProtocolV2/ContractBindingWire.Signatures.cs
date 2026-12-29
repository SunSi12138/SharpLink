namespace SharpLink.Runtime;

internal readonly partial record struct ContractBind
{
    internal HandshakeMethod[]? Methods { get; init; }
}

internal static partial class ContractBindingWire
{
    private const int SignatureBytes = 2 * sizeof(long);

    internal static bool FitsColdBind(int methodCount, int payloadCapacity) =>
        (uint)methodCount <= MaxMethodRoutes && BindBytes + methodCount * SignatureBytes <= payloadCapacity;

    // A fixed-size Bind remains the exact fingerprint form. The optional
    // signature list uses the containing frame length, with no extra count.
    private static bool IsColdBindLength(long size)
        => size is >= BindBytes and <= BindBytes + MaxMethodRoutes * SignatureBytes &&
            (size - BindBytes) % SignatureBytes == 0;

    private static void WriteMethodSignatures(IBufferWriter<byte> output, HandshakeMethod[] methods)
    {
        if (methods.Length > MaxMethodRoutes)
            throw Invalid("Too many Bind method signatures.");
        foreach (var method in methods)
        {
            var bytes = output.GetSpan(SignatureBytes);
            BinaryPrimitives.WriteInt64LittleEndian(bytes, method.MethodId);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], method.SignatureHash);
            output.Advance(SignatureBytes);
        }
    }

    private static HandshakeMethod[]? ReadMethodSignatures(ReadOnlySequence<byte> input)
    {
        if (input.IsEmpty)
            return null;
        var methods = new HandshakeMethod[checked((int)(input.Length / SignatureBytes))];
        var reader = new SequenceReader<byte>(input);
        var seen = new BindingIdentitySet<long>();
        for (var index = 0; index < methods.Length; index++)
        {
            if (!reader.TryReadLittleEndian(out long method) || !reader.TryReadLittleEndian(out long hash) ||
                method == 0 || !seen.Add(method))
                throw Invalid("Invalid or duplicate Bind method signature.");
            methods[index] = new(method, unchecked((ulong)hash));
        }
        return methods;
    }
}
