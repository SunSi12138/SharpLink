using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.IO;
using System.Threading;
using SharpLink.Abstractions;
using SharpLink.Benchmarks;
using SharpLink.Sdk;

[assembly: RpcCodec(typeof(SpillPayload), typeof(SpillPayloadCodec))]

namespace SharpLink.Benchmarks;

public readonly record struct SpillPayload(int Value);

[RpcCodecSemanticIdentity(0x53484D5F5350494CUL, 0x0000000000018000UL)]
public sealed class SpillPayloadCodec : IRpcCodec<SpillPayload>
{
    private const int BodyBytes = 96 * 1024;

    public void Serialize(in SpillPayload value, IBufferWriter<byte> buffer)
    {
        var body = buffer.GetSpan(BodyBytes)[..BodyBytes];
        BinaryPrimitives.WriteInt32LittleEndian(body, value.Value);
        body[sizeof(int)..].Fill(unchecked((byte)value.Value));
        buffer.Advance(BodyBytes);
    }

    public SpillPayload Deserialize(in ReadOnlySequence<byte> buffer)
    {
        var reader = new SequenceReader<byte>(buffer);
        if (buffer.Length != BodyBytes || !reader.TryReadLittleEndian(out int value))
            throw new InvalidDataException("Wrong spill payload size.");
        reader.Advance(BodyBytes - sizeof(int) - 1);
        if (!reader.TryRead(out var last) || last != unchecked((byte)value))
            throw new InvalidDataException("Wrong spill payload tail.");
        return new(value);
    }
}

internal sealed class WriterWaitWitness : IDisposable
{
    private readonly MeterListener _listener = new();
    private long _arms;

    internal WriterWaitWitness()
    {
        _listener.InstrumentPublished = static (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name == "sharplink.shared_memory.waits")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "sharplink.shared_memory.wait_kind" && tag.Value is "writer")
                    Interlocked.Add(ref _arms, value);
        });
        _listener.Start();
    }

    // The counter precedes the await: count arm attempts, not suspensions.
    internal long Arms => Volatile.Read(ref _arms);
    public void Dispose() => _listener.Dispose();
}
