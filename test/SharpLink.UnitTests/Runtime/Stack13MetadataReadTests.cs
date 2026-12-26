using SharpLink.Sdk;
using System.Collections;
using System.Linq;
using System.Buffers.Binary;

namespace SharpLink.UnitTests.Runtime;

public sealed class Stack13MetadataReadTests
{
    [Test]
    public void MetadataShouldDecodeAcrossEveryUtf8BoundaryAndRejectBadEncoding()
    {
        var expected = new SharpLinkMetadata(new KeyValuePair<string, string>("租户🙂", "かな-汉字-🙂"));
        var writer = new ArrayBufferWriter<byte>();
        ProtocolV2PayloadCodec.WriteMetadata(writer, expected);
        var bytes = writer.WrittenSpan.ToArray();
        for (var split = 0; split <= bytes.Length; split++)
        {
            var result = ProtocolV2PayloadCodec.ReadMetadata(Split(bytes, split));
            Check(result.Count == 1 && result[0].Equals(expected[0]), "metadata boundary roundtrip");
        }
        var invalid = new byte[] { 1, 1, (byte)'k', 3, 0xed, 0xa0, 0x80 };
        for (var split = 0; split <= invalid.Length; split++)
        {
            try { _ = ProtocolV2PayloadCodec.ReadMetadata(Split(invalid, split)); throw new Exception("invalid UTF8 accepted"); }
            catch (SharpLinkException exception) { Check(exception.Code == SharpLinkErrorCode.ProtocolViolation, "strict UTF8 protocol error"); }
        }
    }

    [Test]
    public void SnapshotsMustOwnOrderedEntriesAcrossAllPayloadSplits()
    {
        foreach (var count in new[] { 0, 1, 2, 8 })
        {
            var expected = Enumerable.Range(0, count)
                .Select(index => new KeyValuePair<string, string>("租户🙂", index == 0 ? "" : $"值🙂{index}"))
                .ToArray();
            var source = expected.ToArray();
            var metadata = new SharpLinkMetadata(source);
            Array.Clear(source);
            CheckSnapshot(metadata, expected);

            var writer = new ArrayBufferWriter<byte>();
            ProtocolV2PayloadCodec.WriteMetadata(writer, metadata);
            Check(writer.WrittenCount == ProtocolV2PayloadCodec.GetMetadataPayloadLength(metadata), "wire length");
            for (var split = 0; split <= writer.WrittenCount; split++)
            {
                var bytes = writer.WrittenSpan.ToArray();
                var decoded = ProtocolV2PayloadCodec.ReadMetadata(Split(bytes, split));
                Array.Clear(bytes);
                Check(decoded.SequenceEqual(expected), "snapshot must outlive the receive buffer");
                if (split == 0)
                    CheckSnapshot(decoded, expected);
            }
        }
    }

    private static void CheckSnapshot(SharpLinkMetadata metadata, KeyValuePair<string, string>[] expected)
    {
        Check(metadata.Count == expected.Length, "entry count");
        for (var index = 0; index < expected.Length; index++)
            Check(metadata[index].Equals(expected[index]), "indexed entry order");
        foreach (var index in new[] { int.MinValue, -1, expected.Length, int.MaxValue })
            Expect<IndexOutOfRangeException>(() => _ = metadata[index]);

        using var generic = metadata.GetEnumerator();
        var untyped = ((IEnumerable)metadata).GetEnumerator();
        for (var pass = 0; pass < 2; pass++)
        {
            Expect<InvalidOperationException>(() => _ = generic.Current);
            Expect<InvalidOperationException>(() => _ = untyped.Current);
            foreach (var entry in expected)
            {
                Check(generic.MoveNext() && generic.Current.Equals(entry), "generic enumeration");
                Check(untyped.MoveNext() && entry.Equals(untyped.Current), "non-generic enumeration");
            }
            Check(!generic.MoveNext() && !untyped.MoveNext(), "enumeration must finish");
            Check(!generic.MoveNext() && !untyped.MoveNext(), "enumeration must stay finished");
            Expect<InvalidOperationException>(() => _ = generic.Current);
            Expect<InvalidOperationException>(() => _ = untyped.Current);
            generic.Reset();
            untyped.Reset();
        }
    }

    [Test]
    public void ConstructorMustValidateEveryEntryBeforePublishing()
    {
        Check(Expect<ArgumentNullException>(() => new SharpLinkMetadata(null!)).ParamName == "entries", "null array");
        var valid = new KeyValuePair<string, string>("key", "");
        KeyValuePair<string, string>[] invalid = [default, new("", "v"), new("  ", "v"), new("k", null!)];
        foreach (var entry in invalid)
        {
            Check(Expect<ArgumentException>(() => new SharpLinkMetadata(entry)).ParamName == "entries", "first entry");
            Check(Expect<ArgumentException>(() => new SharpLinkMetadata(valid, entry)).ParamName == "entries", "tail entry");
        }
    }

    [Test]
    public void DecoderMustRejectMalformedFirstOrLaterEntriesAndTrailingBytes()
    {
        byte[][] malformed =
        [
            [0, 0], // trailing byte after empty metadata
            [1, 1, 32, 0], // whitespace key
            [1, 1, 0xff, 0], // invalid key encoding
            [1, 1, 97, 0, 0], // trailing byte after first entry
            [2, 1, 97, 0, 0, 1, 98], // empty second key
            [2, 1, 97, 0, 1, 32, 0], // whitespace second key
            [2, 1, 97, 0, 2, 0xc0, 0xaf, 0], // overlong UTF-8
            [2, 1, 97, 0, 1, 98, 3, 0xed, 0xa0, 0x80], // surrogate in second value
            [2, 1, 97, 0, 1, 98, 1], // truncated second value
            [2, 1, 97, 0, 1, 98, 0, 0] // trailing byte after second entry
        ];
        foreach (var bytes in malformed)
        {
            for (var split = 0; split <= bytes.Length; split++)
            {
                var error = Expect<SharpLinkException>(() => ProtocolV2PayloadCodec.ReadMetadata(Split(bytes, split)));
                Check(error.Code == SharpLinkErrorCode.ProtocolViolation, "invalid metadata must fail as a protocol violation");
            }
        }
    }

    private static TException Expect<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException exception) { return exception; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static byte[] Frame(byte[] payload, ProtocolV2FrameFlags flags)
    {
        var a = new byte[15 + payload.Length]; a[0] = ProtocolV2Constants.Magic;
        BinaryPrimitives.WriteInt32LittleEndian(a.AsSpan(1), payload.Length);
        a[5] = (byte)ProtocolV2FrameType.Request; a[6] = (byte)flags;
        BinaryPrimitives.WriteUInt64LittleEndian(a.AsSpan(7), 1); payload.CopyTo(a, 15); return a;
    }

    private static ReadOnlySequence<byte> Split(byte[] bytes, int split)
    {
        var first = new Segment(bytes.AsMemory(0, split)); var last = first.Append(bytes.AsMemory(split));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment(ReadOnlyMemory<byte> memory) : ReadOnlySequenceSegment<byte>
    {
        private bool _initialized;
        internal Segment Append(ReadOnlyMemory<byte> next)
        {
            if (!_initialized) { Memory = memory; _initialized = true; }
            var last = new Segment(next) { Memory = next, RunningIndex = RunningIndex + Memory.Length, _initialized = true };
            Next = last; return last;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
