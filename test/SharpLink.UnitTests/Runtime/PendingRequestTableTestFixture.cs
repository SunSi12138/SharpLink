using System.Reflection;
using SharpLink.Client;

namespace SharpLink.UnitTests.Runtime;

internal static class PendingRequestTableTestFixture
{
    private const BindingFlags SlotFlags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo Directory = typeof(PendingRequestTable).GetField("_transitionSlots", SlotFlags)!;
    private static readonly FieldInfo Cells = Directory.FieldType.GetElementType()!.GetField("Cells")!;
    private static readonly FieldInfo InlineSlot = typeof(PendingRequestTable).GetField("_inlineSlot", SlotFlags)!;
    private static readonly FieldInfo Spare = typeof(PendingRequestTable).GetField("_sparePage", SlotFlags)!;

    internal static Array? CapturePage(PendingRequestTable table, int index)
        => Directory.GetValue(table) is Array pages ? (Array?)Cells.GetValue(pages.GetValue(index)) : null;

    internal static (int Returns, int Pins) CapturePageCounts(PendingRequestTable table, int index)
    {
        int Read(string field) => ((int[])typeof(PendingRequestTable).GetField(field, SlotFlags)!.GetValue(table)!)[index];
        return (Read("_warmReturns"), Read("_pagePins"));
    }

    internal static Array? CaptureSpare(PendingRequestTable table) => (Array?)Spare.GetValue(table);

    internal static Array? CaptureBurstCache(PendingRequestTable table)
        => (Array?)typeof(PendingRequestTable).GetField("_burstPages", SlotFlags)!.GetValue(table);

    internal static IRpcCodecProvider Codecs { get; } = new Int32TestCodecProvider();

    internal static IPendingCallOwner Owner { get; } = new NoOpPendingCallOwner();

    internal static PendingRequestTable Create(
        int capacity = 65_536,
        IPendingCallOwner? owner = null,
        IRpcCodecProvider? codecs = null,
        TimeProvider? timeProvider = null)
        => new(
            capacity,
            codecs ?? Codecs,
            owner ?? Owner,
            timeProvider ?? TimeProvider.System);

    // These test checkpoints hold exactly one live object. Inspect the actual
    // pool object, not a copy, without forcing a second request to grow storage.
    internal static object CaptureSinglePendingCall(PendingRequestTable table)
    {
        var pending = InlineSlot.GetValue(table);
        if (Directory.GetValue(table) is Array pages)
        {
            foreach (var entry in pages)
            {
                if (Cells.GetValue(entry) is not Array slots)
                    continue;
                foreach (var slot in slots)
                {
                    if (slot is null)
                        continue;
                    if (pending is not null)
                        throw new InvalidOperationException("Expected only one live pending call at the test checkpoint.");
                    pending = slot;
                }
            }
        }

        return pending ?? throw new InvalidOperationException("Expected a live pending call at the test checkpoint.");
    }

    private sealed class Int32TestCodecProvider : IRpcCodecProvider
    {
        public IRpcCodec<T> GetCodec<T>()
        {
            if (typeof(T) == typeof(int))
                return (IRpcCodec<T>)(object)Int32Codec.Instance;
            throw new NotSupportedException($"The pending-table fixture has no codec for '{typeof(T).FullName}'.");
        }
    }

    private sealed class NoOpPendingCallOwner : IPendingCallOwner
    {
        public void OnPendingCallRegistered()
        {
        }

        public void OnPendingCallCompleted(in PendingCallCompletion completion)
        {
        }

        public void OnProducerCancellationCallbackFailed(Exception exception)
        {
        }
    }
}
