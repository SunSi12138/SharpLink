using System.Reflection;

namespace SharpLink.IntegrationTests;

[RpcContract]
public interface IFixedArgumentProbe : IService
{
    ValueTask<int> ReadAsync(int number, bool enabled, long amount, CancellationToken cancellationToken);
    ValueTask<int> BitsAsync(bool enabled, float single, double wide, Guid id, TimeSpan duration,
        CancellationToken cancellationToken);
    ValueTask<int> CustomAsync(FixedArgumentCode code, bool enabled, CancellationToken cancellationToken);
}

[RpcCodec(typeof(FixedArgumentCodeCodec))]
public readonly record struct FixedArgumentCode(int Value);

[RpcCodecSemanticIdentity(0x4649584544415247UL, 0x434f44452d763031UL)]
public sealed class FixedArgumentCodeCodec : IRpcCodec<FixedArgumentCode>
{
    public void Serialize(in FixedArgumentCode value, IBufferWriter<byte> buffer)
    {
        buffer.GetSpan(1)[0] = checked((byte)value.Value);
        buffer.Advance(1);
    }

    public FixedArgumentCode Deserialize(in ReadOnlySequence<byte> buffer)
    {
        var reader = new SequenceReader<byte>(buffer);
        if (!reader.TryRead(out var code) || !reader.End)
            throw RpcGeneratedCodecWire.DataLoss("Expected one code byte.");
        return new(code);
    }
}

public sealed class GeneratedUnaryFixedArgumentTests
{
    [Test]
    public async Task FixedArgumentsPreserveValuesAndFailureOrderAcrossSegments()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var prepared = Prepare(context, nameof(IFixedArgumentProbe.ReadAsync));
        const string truncated = "Request fixed argument is truncated.";
        byte[] bytes = [0, 0, 0, 0x80, 1, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x7f];
        await Check(prepared, bytes, expected: int.MinValue);
        for (var length = 0; length < bytes.Length; length++)
            await Check(prepared, bytes[..length], length == sizeof(int) ? MarkerError : truncated);
        await Check(prepared, [.. bytes, 0], "Request contains trailing data.");
        bytes[sizeof(int)] = 0;
        await Check(prepared, bytes, expected: int.MinValue, enabled: false);
        foreach (var marker in new byte[] { 2, 0xff })
        {
            bytes[sizeof(int)] = marker;
            await Check(prepared, bytes, MarkerError);
            await Check(prepared, bytes[..5], MarkerError);
            await Check(prepared, [.. bytes, 0], MarkerError);
        }
    }

    [Test]
    public async Task UnalignedFixedValuesPreserveFloatingPointBitsAndWideFields()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var prepared = Prepare(context, nameof(IFixedArgumentProbe.BitsAsync));
        var id = new Guid("00112233-4455-6677-8899-aabbccddeeff");
        var duration = TimeSpan.FromTicks(-123456789);
        foreach (var (single, wide) in new (int, long)[]
                 {
                     (0x7fc01234, 0x7ff8000000005678L), // Quiet NaNs with nonzero payloads.
                     (int.MinValue, long.MinValue), // Negative zero.
                     (0x7f800000, unchecked((long)0xfff0000000000000UL))
                 })
        {
            var bytes = new byte[37];
            bytes[0] = 1;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), single);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(5), wide);
            id.ToByteArray().CopyTo(bytes, 13);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(29), duration.Ticks);
            await Check(prepared, bytes, expected: single, bits: (wide, id, duration));
        }
    }

    [Test]
    public async Task CustomCodecUsesLengthPrefixedPayloadAfterFixedFields()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var prepared = Prepare(context, nameof(IFixedArgumentProbe.CustomAsync));
        // The Boolean precedes the custom argument on the wire, even though it is declared last.
        await Check(prepared, [1, 1, 0, 0, 0, 42], expected: 42);
        await Check(prepared, [1], "Request argument length is truncated.");
        await Check(prepared, [1, 1, 0, 0, 0], "Request argument length is invalid.");
        await Check(prepared, [1, 2, 0, 0, 0, 42, 43], "Expected one code byte.");
        await Check(prepared, [0xff, 2, 0, 0, 0, 42, 43], MarkerError);
    }

    private const string MarkerError = "Request Boolean marker is missing or non-canonical.";

    private static RpcGeneratedPreparedMethod Prepare(SharpLinkRuntimeContext context, string name)
    {
        var type = typeof(IFixedArgumentProbe);
        var locator = type.Assembly.GetCustomAttribute<SharpLinkGeneratedAssemblyManifestAttribute>()!;
        var manifest = (ISharpLinkGeneratedAssemblyManifest)Activator.CreateInstance(locator.ManifestType)!;
        var contract = manifest.Contracts.Single(item => item.ContractType == type);
        var stub = contract.StubFactory(RpcGeneratedCodecResolver.GetProvider(context, type.Assembly));
        var method = contract.Methods.Single(item => item.Name == name);
        if (!stub.TryPrepareMethod(method.MethodId, out var prepared))
            throw new InvalidOperationException($"Missing generated Unary executor for {name}.");
        return prepared;
    }

    private static async Task Check(RpcGeneratedPreparedMethod prepared, byte[] payload, string? error = null,
        int expected = 0, bool enabled = true, (long Wide, Guid Id, TimeSpan Duration)? bits = null)
    {
        await Invoke(new ReadOnlySequence<byte>(payload));
        byte[] padded = [0xff, 0xfe, 0xfd, .. payload, 0xfc];
        await Invoke(new ReadOnlySequence<byte>(padded, 3, payload.Length));
        for (var offset = 0; offset <= payload.Length; offset++)
        {
            var head = new Segment(payload.AsMemory(0, offset));
            var tail = head.Append(ReadOnlyMemory<byte>.Empty).Append(payload.AsMemory(offset));
            await Invoke(new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length));
        }

        async Task Invoke(ReadOnlySequence<byte> input)
        {
            var probe = new Probe();
            var output = new ArrayBufferWriter<byte>();
            try
            {
                await prepared.Execute(probe, probe, prepared.Descriptor, 1, input, output, default);
            }
            catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.DataLoss &&
                failure.Message == error && probe.Entries == 0 && output.WrittenCount == 0)
            {
                return;
            }
            if (error is not null || probe.Entries != 1 || probe.Enabled != enabled || probe.Bits != bits ||
                output.WrittenCount != sizeof(int) || BinaryPrimitives.ReadInt32LittleEndian(output.WrittenSpan) != expected)
                throw new InvalidOperationException($"Unexpected generated Unary result for {Convert.ToHexString(payload)}.");
        }
    }

    private sealed class Probe : IFixedArgumentProbe, IRpcGeneratedServerBridge
    {
        internal int Entries { get; private set; }
        internal bool Enabled { get; private set; }
        internal (long Wide, Guid Id, TimeSpan Duration)? Bits { get; private set; }

        public void EnsureUserCodeEntry(long requestId, SharpLinkCallContextSnapshot? callContext = null) => Entries++;

        private void RecordEntry(bool enabled)
        {
            if (Entries != 1 || _called)
                throw new InvalidOperationException("Incorrect generated Unary entry order.");
            _called = true;
            Enabled = enabled;
        }

        private bool _called;

        public ValueTask<int> ReadAsync(int number, bool enabled, long amount, CancellationToken cancellationToken)
        {
            RecordEntry(enabled);
            if (amount != long.MaxValue)
                throw new InvalidOperationException("Incorrect long argument offset.");
            return ValueTask.FromResult(number);
        }

        public ValueTask<int> BitsAsync(bool enabled, float single, double wide, Guid id, TimeSpan duration,
            CancellationToken cancellationToken)
        {
            RecordEntry(enabled);
            Bits = (BitConverter.DoubleToInt64Bits(wide), id, duration);
            return ValueTask.FromResult(BitConverter.SingleToInt32Bits(single));
        }

        public ValueTask<int> CustomAsync(FixedArgumentCode code, bool enabled, CancellationToken cancellationToken)
        {
            RecordEntry(enabled);
            return ValueTask.FromResult(code.Value);
        }

        public IAsyncEnumerable<T> CreateInboundStream<T>(long requestId, ushort streamId, IRpcCodec<T> codec,
            bool payloadNullable, CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
            => throw new NotSupportedException();

        public ValueTask PumpOutboundStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> codec, RpcMethodDescriptor method, CancellationToken cancellationToken,
            SharpLinkCallContextSnapshot? callContext = null) => throw new NotSupportedException();
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        internal Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}
