using System.Buffers.Binary;
using System.Collections.Generic;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Protocol;

public partial class ProtocolV2Tests
{
    [Test]
    public void MixedFramesShouldPreserveSegmentPositionsAndIncompleteTail()
    {
        const ProtocolV2FrameFlags oneWay = ProtocolV2FrameFlags.OneWay |
            ProtocolV2FrameFlags.Cancellable | ProtocolV2FrameFlags.HasTimeBudget;
        var timed = new byte[ProtocolV3Constants.RequestPrefixBytes + sizeof(long)];
        BinaryPrimitives.WriteUInt64LittleEndian(timed, RpcRouteId.Pack(1, 1).RawValue);
        BinaryPrimitives.WriteInt64LittleEndian(timed.AsSpan(ProtocolV3Constants.RequestPrefixBytes), TimeSpan.TicksPerSecond);
        var frames = new (ProtocolV2FrameType Type, ProtocolV2FrameFlags Flags, ulong Id, byte[] Body)[]
        {
            (ProtocolV2FrameType.Request, oneWay, 4, timed),
            (ProtocolV2FrameType.Request, 0, 5, timed[..ProtocolV3Constants.RequestPrefixBytes]),
            (ProtocolV2FrameType.StreamData, 0, 5, [1, 0, 42, 43, 44]),
            (ProtocolV2FrameType.StreamComplete, 0, 5, [1, 0]),
            (ProtocolV2FrameType.Response, 0, 5, []),
            (ProtocolV2FrameType.Ping, 0, 0, new byte[sizeof(long)])
        };
        var bytes = new List<byte>();
        foreach (var frame in frames)
            bytes.AddRange(CreateFrame(frame.Type, frame.Flags, frame.Id, frame.Body));
        var wire = bytes.ToArray();
        for (var segmentSize = 1; segmentSize <= wire.Length; segmentSize++)
        {
            var source = CreateSegmented(wire, segmentSize);
            var buffer = source;
            var offset = 0;
            foreach (var frame in frames)
            {
                var length = ProtocolV3Constants.HeaderBytes + frame.Body.Length;
                var partial = buffer.Slice(0, length - 1);
                Ensure(!ProtocolV2FrameParser.TryReadFrame(ref partial, Limits, out _, out _) &&
                       partial.Start.Equals(buffer.Start) && partial.Length == length - 1,
                    "partial frame must retain its header and all available body bytes");
                Ensure(ProtocolV2FrameParser.TryReadFrame(ref buffer, Limits, out var header, out var body) &&
                       header == new ProtocolV2FrameHeader(frame.Type, frame.Flags, frame.Id) &&
                       body.ToArray().AsSpan().SequenceEqual(frame.Body),
                    "a segmented batch must deliver exactly the next frame");
                offset += length;
                Ensure(buffer.Start.Equals(source.GetPosition(offset)) && buffer.Length == wire.Length - offset,
                    "the next read must start at the original pipe position");
            }
        }
    }

    [Test]
    public void FrameBoundaryShouldSurviveEmptySegmentsAndNonzeroOffsets()
    {
        var next = CreateFrame(ProtocolV2FrameType.Response, 0, 9, [7]);
        // Share the backing of repeated chunks so the maximum-sized frame does
        // not need a second large temporary array just to check cursor math.
        const int max = SharpLinkProtocolOptions.MaxMaxFramePayloadBytes;
        var limits = new SharpLinkProtocolOptions { MaxFramePayloadBytes = max };
        var chunk = new byte[64 * 1024];
        var header = MutateHeader(length: max, type: (byte)ProtocolV2FrameType.Response);
        var first = new BufferSegment(new byte[5]);
        var last = first;
        void Append(ReadOnlyMemory<byte> bytes) => last = last.SetNext(new BufferSegment(bytes));
        void Gap()
        {
            Append(ReadOnlyMemory<byte>.Empty);
            Append(ReadOnlyMemory<byte>.Empty);
        }

        Gap();
        Append(header.AsMemory(0, 4));
        Gap();
        Append(header.AsMemory(4));
        Gap();
        for (var written = 0; written < max; written += chunk.Length)
            Append(chunk);
        Gap();
        Append(next);
        Gap();
        var source = new ReadOnlySequence<byte>(first, 5, last, 0);
        var expected = source.Slice(ProtocolV3Constants.HeaderBytes + max);
        var buffer = source;
        Ensure(ProtocolV2FrameParser.TryReadFrame(ref buffer, limits, max, out var frame, out var body) &&
               frame.RequestId == 1 && body.Length == max && buffer.Start.Equals(expected.Start) &&
               buffer.Length == next.Length, "the maximum frame should consume exactly its own bytes");
        Ensure(ProtocolV2FrameParser.TryReadFrame(ref buffer, limits, max, out frame, out body) &&
               frame.RequestId == 9 && body.Length == 1 && body.ToArray()[0] == 7 && buffer.IsEmpty &&
               buffer.Start.Equals(expected.Slice(next.Length).Start),
            "empty segments around a frame boundary must not consume the next header");
    }

    [Test]
    public void InvalidDataFramesShouldFailAtTheOriginalValidationBoundary()
    {
        foreach (var type in new[] { ProtocolV2FrameType.StreamData, ProtocolV2FrameType.StreamComplete })
        {
            CheckViolation(CreateFrame(type, 0, 0, [0, 0]), headerOnly: true);
            CheckViolation(CreateFrame(type, ProtocolV2FrameFlags.OneWay, 1, [0, 0]), headerOnly: true);
            CheckViolation(CreateFrame(type, 0, 1, [0]), headerOnly: false);
        }
        CheckViolation(CreateFrame(ProtocolV2FrameType.StreamComplete, 0, 1, [0, 0, 1]), headerOnly: false);
        CheckViolation(CreateFrame(ProtocolV2FrameType.Request,
            ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.HasReturn, 1,
            new byte[ProtocolV3Constants.RequestPrefixBytes]), headerOnly: true);
        CheckViolation(CreateFrame(ProtocolV2FrameType.Request,
            ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.HasTimeBudget, 1,
            new byte[ProtocolV3Constants.RequestPrefixBytes + sizeof(long) - 1]), headerOnly: false);

        static void CheckViolation(byte[] bytes, bool headerOnly)
        {
            var frame = CreateSegmented(bytes, 2);
            if (headerOnly)
                frame = frame.Slice(0, ProtocolV3Constants.HeaderBytes);
            else
            {
                var partial = frame.Slice(0, frame.Length - 1);
                Ensure(!ProtocolV2FrameParser.TryReadFrame(ref partial, Limits, out _, out _) &&
                       partial.Start.Equals(frame.Start), "wait for the entire body before checking its shape");
            }
            var start = frame.Start;
            try
            {
                ProtocolV2FrameParser.TryReadFrame(ref frame, Limits, out _, out _);
                throw new InvalidOperationException("expected invalid frame to be rejected");
            }
            catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.ProtocolViolation)
            {
                Ensure(frame.Start.Equals(start), "failed validation must not consume input");
            }
        }
    }
}
