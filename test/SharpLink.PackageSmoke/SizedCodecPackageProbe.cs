using System.Buffers;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.PackageSmoke;

// This contract supplies an ordinary DTO to the packaged source generator,
// not an adapter or a mock implementation of the sized-codec interfaces.
[RpcContract]
public interface ISizedCodecPackageContract : IService
{
    [NonCancellable]
    ValueTask<SizedCodecPackagePayload> EchoAsync(SizedCodecPackagePayload value);
}

public sealed class SizedCodecPackagePayload
{
    public string Text { get; set; } = string.Empty;

    public int Value { get; set; }
}

internal static class SizedCodecPackageProbe
{
    public static void Run()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var codec = RpcGeneratedCodecResolver.GetProvider(runtime, typeof(ISizedCodecPackageContract).Assembly)
            .GetCodec<SizedCodecPackagePayload>();
        var value = new SizedCodecPackagePayload { Text = "packaged café", Value = 73 };
        using var ordinary = new PooledByteBufferWriter();
        codec.Serialize(in value, ordinary);

        if (codec is not IRpcSizedCodec<SizedCodecPackagePayload> sized ||
            !sized.CanExactSize || !sized.TryGetEncodedSize(in value, out var expectedSize) ||
            expectedSize != ordinary.WrittenCount)
            throw new InvalidOperationException("Packaged generated codec did not report its exact encoded size.");

        if (!sized.TryGetEncodedSize(in value, out var size, out IRpcSizedCodecSnapshot? snapshot) ||
            snapshot is null)
            throw new InvalidOperationException("Packaged generated codec did not capture a sizing snapshot.");

        using var captured = new PooledByteBufferWriter();
        try
        {
            // The sized write must use the captured values, not read this changed object again.
            value.Text = "changed after sizing";
            value.Value = -1;
            sized.SerializeSized(in value, captured, size, snapshot);
            if (size != expectedSize || !captured.WrittenSpan.SequenceEqual(ordinary.WrittenSpan))
                throw new InvalidOperationException("Packaged sized codec did not preserve the captured bytes.");
        }
        finally
        {
            sized.ReleaseSnapshot(snapshot);
        }

        var data = new ReadOnlySequence<byte>(captured.WrittenMemory);
        var decoded = codec.Deserialize(in data);
        if (decoded is not { Text: "packaged café", Value: 73 })
            throw new InvalidOperationException("Packaged sized codec did not round-trip captured values.");

        Console.WriteLine("SIZED_CODEC_PACKAGE_PASS size+snapshot+round-trip");
    }
}
