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
        var pages = (RpcRouteTable<object>.Slot[][])typeof(RpcRouteTable<object>)
            .GetField("_pages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table)!;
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
}
