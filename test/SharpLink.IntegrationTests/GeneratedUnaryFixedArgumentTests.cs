using System.Reflection;

namespace SharpLink.IntegrationTests;

[RpcContract]
public interface IFixedArgumentProbe : IService
{
    ValueTask<int> ReadAsync(int number, bool enabled, long amount, CancellationToken cancellationToken);
}

public sealed class GeneratedUnaryFixedArgumentTests
{
    [Test]
    public async Task FixedArgumentsPreserveValuesAndFailureOrderAcrossSegments()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var type = typeof(IFixedArgumentProbe);
        var locator = type.Assembly.GetCustomAttribute<SharpLinkGeneratedAssemblyManifestAttribute>()!;
        var manifest = (ISharpLinkGeneratedAssemblyManifest)Activator.CreateInstance(locator.ManifestType)!;
        var contract = manifest.Contracts.Single(item => item.ContractType == type);
        var stub = contract.StubFactory(context.Codecs);
        if (!stub.TryPrepareMethod(contract.Methods.Single().MethodId, out var prepared))
            throw new InvalidOperationException("Missing generated Unary executor.");

        const string truncated = "Request fixed argument is truncated.";
        const string marker = "Request Boolean marker is missing or non-canonical.";
        byte[] bytes = [.. BitConverter.GetBytes(int.MinValue), 1, .. BitConverter.GetBytes(long.MaxValue)];
        await Check(bytes, null);
        for (var length = 0; length < bytes.Length; length++)
            await Check(bytes[..length], length == sizeof(int) ? marker : truncated);
        await Check([.. bytes, 0], "Request contains trailing data.");
        bytes[sizeof(int)] = 2;
        await Check(bytes, marker);
        await Check([.. bytes, 0], marker);

        async Task Check(byte[] payload, string? error)
        {
            await Invoke(new ReadOnlySequence<byte>(payload));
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
                if (error is not null || probe.Entries != 1 || output.WrittenCount != sizeof(int) ||
                    BinaryPrimitives.ReadInt32LittleEndian(output.WrittenSpan) != int.MinValue)
                    throw new InvalidOperationException("Unexpected generated Unary dispatch result.");
            }
        }
    }

    private sealed class Probe : IFixedArgumentProbe, IRpcGeneratedServerBridge
    {
        internal int Entries { get; private set; }

        public void EnsureUserCodeEntry(long requestId, SharpLinkCallContextSnapshot? callContext = null) => Entries++;

        public ValueTask<int> ReadAsync(int number, bool enabled, long amount, CancellationToken cancellationToken)
        {
            if (Entries != 1 || !enabled || amount != long.MaxValue)
                throw new InvalidOperationException("Incorrect argument offsets or entry order.");
            return ValueTask.FromResult(number);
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
