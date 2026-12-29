using System.Reflection;
using SharpLink.Client;

namespace SharpLink.UnitTests.Runtime;

internal static class PendingRequestTableTestFixture
{
    private const BindingFlags SlotFlags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo Directory = typeof(PendingRequestTable).GetField("_transitionSlots", SlotFlags)!;
    private static readonly Type Group = Directory.FieldType.GetElementType()!;
    private static readonly FieldInfo Entries = Group.GetField("Entries", SlotFlags)!;
    private static readonly FieldInfo Cells = Entries.FieldType.GetElementType()!.GetField("Cells")!;
    private static readonly FieldInfo InlineSlot = typeof(PendingRequestTable).GetField("_inlineSlot", SlotFlags)!;
    private static readonly FieldInfo Spare = typeof(PendingRequestTable).GetField("_sparePage", SlotFlags)!;

    private static object? CaptureGroup(PendingRequestTable table, int index)
        => (Directory.GetValue(table) as Array)?.GetValue(index / 16);

    internal static Array? CapturePage(PendingRequestTable table, int index)
        => CaptureGroup(table, index) is { } group
            ? (Array?)Cells.GetValue(((Array)Entries.GetValue(group)!).GetValue(index % 16)) : null;

    internal static (int Returns, int Pins) CapturePageCounts(PendingRequestTable table, int index)
    {
        var group = CaptureGroup(table, index)!;
        int Read(string field) => ((int[])Group.GetField(field, SlotFlags)!.GetValue(group)!)[index % 16];
        return (Read("WarmReturns"), Read("Pins"));
    }

    internal static (int Roots, int Entries) DirectoryShape(PendingRequestTable table)
    {
        if (Directory.GetValue(table) is not Array groups)
            return default;
        var count = 0;
        foreach (var group in groups)
        {
            if (group is null)
                continue;
            count += ((Array)Entries.GetValue(group)!).Length;
        }
        return (groups.Length, count);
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
        if (Directory.GetValue(table) is Array groups)
        {
            foreach (var group in groups)
            {
                if (group is null)
                    continue;
                foreach (var entry in (Array)Entries.GetValue(group)!)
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
