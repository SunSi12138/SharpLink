using SharpLink.Sdk;
using System.Linq;
using System.Buffers.Binary;

namespace SharpLink.UnitTests.Runtime;

public sealed class Stack13HeaderSpanTests
{
    [Test]
    public void ParsingFirstFrameShouldNotConsumeSecondFrameAtAnySplit()
    {
        var a = Frame(new byte[24], ProtocolV2FrameFlags.HasReturn);
        var b = Frame(new byte[16], 0);
        var bytes = a.Concat(b).ToArray();
        for (var split = 0; split <= bytes.Length; split++)
        {
            var buffer = Split(bytes, split);
            Check(ProtocolV2FrameParser.TryReadFrame(ref buffer, new(), out _, out var payload), "first complete");
            Check(payload.Length == 24 && buffer.Length == b.Length, "second preserved");
            Check(ProtocolV2FrameParser.TryReadFrame(ref buffer, new(), out _, out payload), "second complete");
            Check(payload.Length == 16 && buffer.IsEmpty, "second consumed exactly");
        }
    }

    [Test]
    public void OrdinaryRpcHeadersPreservePayloadAndWaitForRemainingBytes()
    {
        var limits = new SharpLinkProtocolOptions();
        const ulong requestId = 17;
        var flags = ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.HasTimeBudget |
                    ProtocolV2FrameFlags.Cancellable;
        var requestBody = new byte[ProtocolV3Constants.RequestPrefixBytes + sizeof(long) + sizeof(int)];
        BinaryPrimitives.WriteUInt64LittleEndian(requestBody, RpcRouteId.Pack(1, 1).RawValue);
        BinaryPrimitives.WriteInt64LittleEndian(requestBody.AsSpan(ProtocolV3Constants.RequestPrefixBytes), TimeSpan.FromSeconds(2).Ticks);
        BinaryPrimitives.WriteInt32LittleEndian(requestBody.AsSpan(ProtocolV3Constants.RequestPrefixBytes + sizeof(long)), 42);
        var responseBody = new byte[] { 42, 0, 0, 0 };
        var request = Frame(requestBody, flags, requestId: requestId);
        var response = Frame(responseBody, ProtocolV2FrameFlags.None, ProtocolV2FrameType.Response, requestId);
        var bytes = request.Concat(response).ToArray();

        for (var split = 0; split <= bytes.Length; split++)
        {
            var buffer = Split(bytes, split);
            var incomplete = buffer.Slice(0, request.Length - 1);
            var start = incomplete.Start;
            Check(!ProtocolV2FrameParser.TryReadFrame(ref incomplete, limits, out _, out _) &&
                incomplete.Start.Equals(start) && incomplete.Length == request.Length - 1,
                "wait for the last byte of the ordinary request without consuming the header");
            Check(ProtocolV2FrameParser.TryReadFrame(ref buffer, limits, out var header, out var payload) &&
                header == new ProtocolV2FrameHeader(ProtocolV2FrameType.Request, flags, requestId) &&
                payload.ToArray().SequenceEqual(requestBody), "preserve ordinary request header and payload");
            Check(ProtocolV2FrameParser.TryReadFrame(ref buffer, limits, out header, out payload) &&
                header == new ProtocolV2FrameHeader(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, requestId) &&
                payload.ToArray().SequenceEqual(responseBody) && buffer.IsEmpty,
                "preserve ordinary response header and payload");
        }
    }

    private static byte[] Frame(byte[] payload, ProtocolV2FrameFlags flags,
        ProtocolV2FrameType type = ProtocolV2FrameType.Request, ulong requestId = 1)
    {
        var frame = new byte[ProtocolV3Constants.HeaderBytes + payload.Length];
        ProtocolV3FrameWriter.WriteHeader(frame, type, flags, RpcFramePriorityClassifier.Classify(type),
            payload.Length, requestId);
        payload.CopyTo(frame, ProtocolV3Constants.HeaderBytes);
        return frame;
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
