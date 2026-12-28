using SharpLink.Sdk;
using System.Linq;
using System.Buffers.Binary;

namespace SharpLink.UnitTests.Runtime;

public sealed class Stack13RequestShapeTests
{
    [Test]
    public void FixedRequestValidationShouldRetainRoutingAndBudgetTruncationChecks()
    {
        foreach (var timed in new[] { false, true })
        {
            var minimum = ProtocolV3Constants.RequestPrefixBytes + (timed ? sizeof(long) : 0);
            for (var length = 0; length <= 32; length++)
            {
                var body = new byte[length];
                if (length >= ProtocolV3Constants.RequestPrefixBytes)
                    BinaryPrimitives.WriteUInt64LittleEndian(body, RpcRouteId.Pack(1, 1).RawValue);
                var bytes = Frame(body, timed ? ProtocolV2FrameFlags.HasTimeBudget : 0);
                for (var split = 0; split <= bytes.Length; split++)
                {
                    var buffer = Split(bytes, split);
                    var start = buffer.Start;
                    try
                    {
                        var ok = ProtocolV2FrameParser.TryReadFrame(ref buffer, new(), out _, out var payload);
                        Check(length >= minimum && ok && payload.Length == length && buffer.IsEmpty, "fixed request valid boundary");
                    }
                    catch (SharpLinkException exception)
                    {
                        Check(length < minimum, "unexpected fixed validation error");
                        Check(exception.Code == SharpLinkErrorCode.ProtocolViolation && buffer.Start.Equals(start), "error without source consumption");
                    }
                }
            }
        }
    }

    private static byte[] Frame(byte[] payload, ProtocolV2FrameFlags flags)
    {
        const ProtocolV2FrameType type = ProtocolV2FrameType.Request;
        const ulong requestId = 1;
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
