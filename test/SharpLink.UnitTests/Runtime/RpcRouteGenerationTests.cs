using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

public sealed class RpcRouteGenerationTests
{
    [Test]
    public async Task RetiredSlotCapturedByReaderNeverPublishesAnotherGeneration()
    {
        var table = new RpcRouteTable<object>(maxSlots: 1);
        var first = table.Allocate(new object());
        // Hold the exact slot reference a reader could have captured just before
        // incrementing ActiveCalls. No timing dependency or production hook.
        var pages = CapturePages(table);
        var captured = pages[0][1];
        await Assert.That(table.BeginDrain(first)).IsTrue();
        await Assert.That(table.TryRelease(first)).IsTrue();
        var replacement = new object();
        var second = table.Allocate(replacement);
        await Assert.That(first.SlotIndex).IsEqualTo(second.SlotIndex);
        await Assert.That(captured.Target).IsNull();
        await Assert.That(captured.Draining).IsEqualTo(1);
        await Assert.That(table.TryEnterDispatch(first, out _, out _)).IsFalse();
        await Assert.That(table.TryEnterDispatch(second, out var target, out var lease)).IsTrue();
        using (lease)
        {
            await Assert.That(ReferenceEquals(target, replacement)).IsTrue();
            await Assert.That(table.TryRelease(second)).IsFalse();
        }
        await Assert.That(table.TryRelease(second)).IsTrue();
        table.ClearAll();
        var last = table.Allocate(new object());
        await Assert.That(last.Generation > second.Generation).IsTrue();
        await Assert.That(table.TryEnterDispatch(second, out _, out _)).IsFalse();
    }

    [Test]
    public async Task RouteDirectoryGrowsOnlyAtPageBoundariesAndIncludesTheLastSlot()
    {
        const int capacity = ContractBindingWire.MaxMethodRoutes;
        var table = new RpcRouteTable<object>(capacity);
        var target = new object();
        await Assert.That(CapturePages(table).Length).IsEqualTo(0);
        var future = RpcRouteId.Pack(capacity, capacity);
        await Assert.That(table.TryEnterDispatch(future, out _, out _)).IsFalse();
        for (var i = 1; i < 64; i++)
            table.Allocate(target);
        await Assert.That(CapturePages(table).Length).IsEqualTo(1);
        table.Allocate(target);
        await Assert.That(CapturePages(table).Length).IsEqualTo(2);
        for (var i = 65; i < capacity; i++)
            table.Allocate(target);
        await Assert.That(CapturePages(table).Length).IsEqualTo(capacity / 64);
        var last = table.Allocate(target);
        await Assert.That(last).IsEqualTo(future);
        await Assert.That(CapturePages(table).Length).IsEqualTo(capacity / 64 + 1);
        await Assert.That(table.TryEnterDispatch(last, out var resolved, out var lease)).IsTrue();
        using (lease)
            await Assert.That(ReferenceEquals(resolved, target)).IsTrue();

        var exhausted = false;
        try { table.Allocate(target); }
        catch (InvalidOperationException) { exhausted = true; }
        await Assert.That(exhausted).IsTrue();
        await Assert.That(table.ActiveRouteCount).IsEqualTo(capacity);
        table.ClearAll();
        await Assert.That(CapturePages(table).Length).IsEqualTo(0);
        await Assert.That(table.TryEnterDispatch(last, out _, out _)).IsFalse();
        var firstAgain = table.Allocate(target);
        await Assert.That(firstAgain.Generation > last.Generation).IsTrue();
        await Assert.That(CapturePages(table).Length).IsEqualTo(1);
    }

    [Test]
    public async Task GrowthPreservesLeasesAndRetirementInOlderDirectorySnapshots()
    {
        var table = new RpcRouteTable<object>(128);
        var first = table.Allocate(new object());
        var captured = CapturePages(table);
        var original = captured[0][1];
        await Assert.That(table.TryEnterDispatch(first, out _, out var lease)).IsTrue();
        using (lease)
        {
            // Keep a reader pinned while another thread crosses both boundaries.
            // A copied slot would lose the live lease or fail to retire the old target.
            var released = await Task.Run(() =>
            {
                for (var i = 2; i <= 128; i++)
                    table.Allocate(new object());
                return table.TryRelease(first);
            });
            await Assert.That(released).IsFalse();
            var expanded = CapturePages(table);
            await Assert.That(expanded.Length).IsEqualTo(3);
            await Assert.That(ReferenceEquals(captured[0], expanded[0])).IsTrue();
            await Assert.That(original.Draining).IsEqualTo(1);
            await Assert.That(table.TryEnterDispatch(first, out _, out _)).IsFalse();
        }

        await Assert.That(table.TryRelease(first)).IsTrue();
        await Assert.That(original.Target).IsNull();
        var replacement = new object();
        var next = table.Allocate(replacement);
        await Assert.That(next.SlotIndex).IsEqualTo(first.SlotIndex);
        await Assert.That(next.Generation > first.Generation).IsTrue();
        await Assert.That(ReferenceEquals(captured[0][1].Target, replacement)).IsTrue();
        await Assert.That(table.TryEnterDispatch(first, out _, out _)).IsFalse();
        table.ClearAll();
        await Assert.That(captured[0][1].Target).IsNull();
    }

    [Test]
    public async Task CompactPageSharesPinnedSlotsAcrossGrowthAndReleasesStorageAtIdle()
    {
        var table = new RpcRouteTable<object>(128);
        var first = table.Allocate(new object());
        var compact = CapturePages(table)[0];
        await Assert.That(compact.Length).IsEqualTo(4);
        var future = RpcRouteId.Pack(63, 63);
        await Assert.That(table.TryEnterDispatch(future, out _, out _)).IsFalse();
        await Assert.That(table.BeginDrain(future)).IsFalse();
        await Assert.That(table.TryRelease(future)).IsFalse();

        var added = new RpcRouteId[127];
        await Assert.That(table.TryEnterDispatch(first, out _, out var lease)).IsTrue();
        using (lease)
        {
            await Task.Run(() =>
            {
                for (var i = 0; i < added.Length; i++)
                    added[i] = table.Allocate(new object());
            });
            var expanded = CapturePages(table)[0];
            await Assert.That(expanded.Length).IsEqualTo(64);
            await Assert.That(ReferenceEquals(compact[1], expanded[1])).IsTrue();
            await Assert.That(table.TryRelease(first)).IsFalse();
            await Assert.That(compact[1].Draining).IsEqualTo(1);
        }
        await Assert.That(table.TryRelease(first)).IsTrue();
        await Assert.That(compact[1].Target).IsNull();
        foreach (var route in added)
            await Assert.That(table.TryRelease(route)).IsTrue();
        await Assert.That(CapturePages(table).Length).IsEqualTo(0);
        var next = table.Allocate(new object());
        await Assert.That(next.SlotIndex).IsEqualTo(first.SlotIndex);
        await Assert.That(next.Generation > added[^1].Generation).IsTrue();
        await Assert.That(CapturePages(table)[0].Length).IsEqualTo(4);
        await Assert.That(table.TryEnterDispatch(first, out _, out _)).IsFalse();
        await Assert.That(table.TryRelease(added[^1])).IsFalse();
    }

    private static RpcRouteTable<object>.Slot[][] CapturePages(RpcRouteTable<object> table)
        => (RpcRouteTable<object>.Slot[][])typeof(RpcRouteTable<object>)
            .GetField("_pages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table)!;
}
