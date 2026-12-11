using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using SharpLink.Abstractions;
using SharpLink.Sdk;

[assembly: RpcCodecAdapterRegistration(typeof(SharpLink.DynamicPlugin.CooperativePayloadCodecAdapter),
    "sharplink.tests.cooperative-payload/v1")]

namespace SharpLink.DynamicPlugin;

[RpcContract]
public interface IRuntimeCooperativePayloadProbe : IService
{
    ValueTask<CooperativePayload> ProduceAsync(bool inline, CancellationToken cancellationToken);
}

[RpcCodecAdapter(typeof(CooperativePayloadCodecAdapter))]
public readonly record struct CooperativePayload(int Value);

[RpcCodecSemanticIdentity(0x8492b96fd46dd073UL, 0x17f659e133a44c22UL)]
public sealed class CooperativePayloadCodecAdapter : IRpcCodecAdapter
{
    public string AdapterId => "sharplink.tests.cooperative-payload/v1";
    public IRpcCodecAdapterScope CreateScope() => new Scope();

    private sealed class Scope : IRpcCodecAdapterScope
    {
        private readonly CooperativePayloadCodec _codec = new();

        public IRpcCodec<T> CreateCodec<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>()
            => _codec as IRpcCodec<T> ?? throw new NotSupportedException($"No reading codec for {typeof(T)}.");

        public void Dispose() => _codec.Dispose();
    }
}

public sealed class CooperativePayloadCodec : IRpcCodec<CooperativePayload>, IDisposable
{
    public static int Serialized;
    public static int Deserialized;
    public static int Disposed;
    private static object? _lastWriter;
    public static object? LastWriter => Volatile.Read(ref _lastWriter);
    private bool _disposed;

    public void Serialize(in CooperativePayload value, IBufferWriter<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(4), value.Value);
        buffer.Advance(4);
        Volatile.Write(ref _lastWriter, buffer);
        Interlocked.Increment(ref Serialized);
    }

    public CooperativePayload Deserialize(in ReadOnlySequence<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Span<byte> bytes = stackalloc byte[4];
        buffer.CopyTo(bytes);
        var value = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        ObjectDisposedException.ThrowIf(_disposed, this);
        Interlocked.Increment(ref Deserialized);
        return new(value);
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Increment(ref Disposed);
    }
}

