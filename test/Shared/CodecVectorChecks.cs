using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;

namespace SharpLink;

internal static class CodecVectorChecks
{
    internal static string EnvironmentTag => EnvironmentTagFor(AppContext.TargetFrameworkName);

    // The parent checks Emit against the echoed bytes. The child constructs the static CLR value independently.
    internal static byte[] RoundTrip<T>(string name, IRpcCodec<T> codec, T value, byte[] expected)
    {
        using var writer = new Runtime.PooledByteBufferWriter(expected.Length + 16);
        byte[] Encode(T item)
        {
            writer.Clear();
            // A fresh zeroed array could mask missing writes in an absent or aligned nullable slot.
            writer.GetSpan(expected.Length).Fill(0xCC);
            codec.Serialize(item, writer);
            return writer.WrittenSpan.ToArray();
        }

        if (!Encode(value).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"{name} encoded as {Convert.ToHexString(writer.WrittenSpan)}.");
        var result = Encode(codec.Deserialize(new ReadOnlySequence<byte>(expected))!);
        if (!result.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"{name} failed a contiguous decode.");
        for (var split = 0; split <= expected.Length; split++)
        {
            var sequence = Split(expected, split);
            if (!Encode(codec.Deserialize(sequence)!).AsSpan().SequenceEqual(expected))
                throw new InvalidDataException($"{name} failed at split {split}.");
        }
        for (var length = 0; length < expected.Length; length++)
        {
            var prefix = expected.AsMemory(0, length);
            Reject(new ReadOnlySequence<byte>(prefix));
            // Force the segmented header reader on every prefix long enough to split.
            if (length > 1) Reject(Split(prefix, 1));
        }
        byte[] trailing = [.. expected, 0];
        Reject(new ReadOnlySequence<byte>(trailing));
        // A complete value in the first segment must not hide a trailing segment.
        Reject(Split(trailing, expected.Length));
        if (expected.Length > 1) Reject(Split(trailing, 1));
        return result;

        static ReadOnlySequence<byte> Split(ReadOnlyMemory<byte> bytes, int offset)
        {
            var first = new Segment(bytes[..offset]);
            var last = first.Append(bytes[offset..]);
            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        void Reject(ReadOnlySequence<byte> invalid)
        {
            try { _ = codec.Deserialize(invalid); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DataLoss) { return; }
            throw new InvalidDataException(
                $"{name} accepted {invalid.Length} bytes instead of {expected.Length} (first segment {invalid.FirstSpan.Length}).");
        }
    }

    internal static string EnvironmentTagFor(string? framework) =>
        $"TFM={framework} OS={RuntimeInformation.OSDescription} " +
        $"arch={RuntimeInformation.ProcessArchitecture} schema={SharpLinkGeneratedManifestVersions.Schema}";

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> bytes) => Memory = bytes;

        internal Segment Append(ReadOnlyMemory<byte> bytes)
        {
            var next = new Segment(bytes) { RunningIndex = Memory.Length };
            Next = next;
            return next;
        }
    }
}
