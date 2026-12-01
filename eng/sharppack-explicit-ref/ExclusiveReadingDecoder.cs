using System.Buffers;
using SharpLink.Abstractions;
using SharpLink.Serializer.SharpPack;
using SharpPack;

namespace SharpPackRefExperiment;

// Research only. This operates on an exclusive caller slot, not an RPC stream's ordinary items.
// The caller exclusively owns the graph. No references from it may be published or concurrently
// inspected; another read invalidates previous views. scoped ref alone cannot enforce that rule.
// A valid read can replace/clear the slot. On any failure the slot is null and the old graph
// (including any cache reached during decoding) is discarded, never retried or reused.
internal sealed class ExclusiveReadingDecoder
{
    private readonly SharpPackSerializerContext _context = new SharpPackSerializerContextBuilder()
        .Register<Reading>(new FreshEquivalentReadingFormatter())
        .Build();

    // Contrast the same exact formatter through the old fresh-allocation adapter.
    internal IRpcCodec<Reading> CreateFreshControl() => SharpPackRpcCodec.Create<Reading>(_context);

    internal void Read(in ReadOnlySequence<byte> bytes, scoped ref Reading? slot, bool nullable = false)
    {
        var scratch = slot;
        slot = null;
        try
        {
            var consumed = SharpPackSerializer.Deserialize(in bytes, ref scratch, _context);
            if (consumed != bytes.Length)
                throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Experimental SharpPack payload has trailing bytes.");
            if (!nullable && scratch is null)
                throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Experimental SharpPack payload is null.");
            slot = scratch;
        }
        catch (Exception error) when (SharpPackRpcCodec<Reading>.ShouldWrap(error))
        {
            throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Experimental SharpPack overwrite failed.", error);
        }
    }
}

// Opt-in on one sealed, constructor-trivial DTO. No arbitrary root/nested formatter can
// override this policy: the experiment builds and exclusively owns the context graph.
// Legacy fresh values are the definition of each absent member, not previous scratch values.
internal sealed class FreshEquivalentReadingFormatter : SharpPackFormatter<Reading>
{
    internal const int MaxReusableSampleCapacity = 1024;

    public override void Serialize<TBufferWriter>(
        ref SharpPackWriter<TBufferWriter> writer,
        scoped ref Reading? value)
    {
        if (value is null)
        {
            writer.WriteNullObjectHeader();
            return;
        }

        writer.WriteObjectHeader(4);
        writer.WriteUnmanaged(value.Id, value.Stamp);
        writer.WriteValue(value.Samples);
        writer.WriteString(value.Tag);
    }

    public override void Deserialize(ref SharpPackReader reader, scoped ref Reading? value)
    {
        if (!reader.TryReadObjectHeader(out var count))
        {
            value = null;
            return;
        }

        if (count > 4)
            SharpPackSerializationException.ThrowInvalidPropertyCount(typeof(Reading), 4, count);

        // Stock SharpPack's canonical ordering is declaration order. Field count 0..3
        // is wire-compatible with an older writer; do not seed missing scalars/refs from the slot.
        int id = 0;
        long stamp = 0;
        List<int>? samples = null;
        string? tag = null;
        if (count >= 1)
            reader.ReadUnmanaged(out id);
        if (count >= 2)
            reader.ReadUnmanaged(out stamp);
        if (count >= 3)
        {
            var old = value?.Samples;
            if (old is not null && old.Capacity <= MaxReusableSampleCapacity)
                samples = old;
            reader.ReadValue(ref samples);
        }
        if (count >= 4)
            tag = reader.ReadString();

        value ??= new();
        value.Id = id;
        value.Stamp = stamp;
        value.Samples = samples;
        value.Tag = tag;
    }
}
