using System.Reflection;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public sealed partial class PendingRequestTableCompletionTests
{
    [Test]
    [NotInParallel]
    public async Task InterruptedPageDetachMustStillCompleteAndRefundTheCall()
    {
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(512, owner);
        var inline = table.Rent<int>(out var inlineId);
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out var id, owner);
        for (var skip = 0; skip < 254; skip++)
            table.AllocateRequestId();
        var warm = table.Rent<int>(out var warmId);
        var payload = new ReadOnlySequence<byte>(new byte[] { 42, 0, 0, 0 });
        if (id != 3 || (warmId >> 1) != 256 || !table.Dispatch(inlineId, ref payload))
            throw new InvalidOperationException("Expected one non-warm call on page 0 and a warm page 1.");
        _ = await inline.AsValueTask();

        InterruptPageCleanup(table, () => table.Dispatch(id, ref payload), () => !table.Contains(id));
        if (!operation.AsValueTask().IsCompleted || await operation.AsValueTask() != 42 ||
            owner.Completed != 2 || owner.Observed != 1 || owner.References != 0 ||
            table.ActiveCount != 1 || table.Count != 1 || table.AttachedSlotCount != 256)
            throw new InvalidOperationException("Page interruption stranded a result, observer, page or permit.");
        if (!table.Dispatch(warmId, ref payload) || await warm.AsValueTask() != 42 || table.ActiveCount != 0)
            throw new InvalidOperationException("The other page did not remain independently usable.");
    }

    [Test]
    public async Task PeerRequestIdParityDomainsShouldUseEverySlot()
    {
        var codecs = new SharpLinkRuntimeContextBuilder().Build();
        try
        {
            foreach (var role in new[] { PeerTransportRole.Dialer, PeerTransportRole.Listener })
            {
                var owner = new RecordingOwner();
                using var table = new PendingRequestTable(16, codecs.Codecs, owner, TimeProvider.System, role);
                var ids = new long[16];
                var ops = new RpcRequestOperation<int>[16];
                for (var i = 0; i < 16; i++)
                {
                    ops[i] = table.Rent<int>(out ids[i]);
                    var expected = (role == PeerTransportRole.Dialer ? 1L : 2L) + 2L * i;
                    if (ids[i] != expected)
                        throw new InvalidOperationException($"Unexpected request ID {ids[i]} for {role}.");
                    // Flipping the low bit hits the same slot in the opposite domain.
                    if (table.TryComplete(ids[i] ^ 1L, PendingCallCompletionReason.RemoteError))
                        throw new InvalidOperationException("An opposite-domain terminal claimed a live request.");
                }
                if (table.ActiveCount != 16 || table.Count != 16)
                    throw new InvalidOperationException("Parity domain failed to utilize 100% of table slots.");

                var payload = new ReadOnlySequence<byte>(new byte[] { 7, 0, 0, 0 });
                for (var i = 0; i < 16; i++)
                {
                    if (!table.Dispatch(ids[i], ref payload) || await ops[i].AsValueTask() != 7)
                        throw new InvalidOperationException($"Dispatch failed for parity id={ids[i]}.");
                }
                if (table.ActiveCount != 0)
                    throw new InvalidOperationException("Parity table did not drain to zero.");
            }
        }
        finally
        {
            codecs.Dispose();
        }
    }

    [Test]
    [NotInParallel]
    public void InterruptedCacheDropMustStillCloseTheSlotSignal()
    {
        using var table = PendingRequestTableTestFixture.Create(2);
        var first = table.Rent<int>(out var firstId);
        var second = table.Rent<int>(out var secondId);
        table.TryComplete(firstId, PendingCallCompletionReason.DeadlineExceeded);
        table.TryComplete(secondId, PendingCallCompletionReason.DeadlineExceeded);
        ExpectDeadline(first);
        ExpectDeadline(second);

        InterruptPageCleanup(table, table.Dispose, () => table.AttachedSlotCount == 2);
        var signalDisposed = typeof(PendingRequestTable)
            .GetField("_slotAvailableDisposed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table);
        if (signalDisposed is not 1 || table.AttachedSlotCount != 0 || table.ActiveCount != 0)
            throw new InvalidOperationException("An interrupted close left the cache or semaphore live.");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public void InterruptedDeadlinePageDetachShouldReportCleanupAndPreserveClockFailure(bool failNextPage)
    {
        var clock = new FailingClock();
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(512, owner, timeProvider: clock);
        var inline = table.Rent<int>(out var inlineId);
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(TimeSpan.FromSeconds(1), clock), default, out _);
        for (var skip = 0; skip < 254; skip++)
            table.AllocateRequestId();
        var later = RpcDeadline.Create(TimeSpan.FromSeconds(3), clock);
        var second = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, later, default, out _);
        table.TryComplete(inlineId, PendingCallCompletionReason.DeadlineExceeded);
        ExpectDeadline(inline);

        // The first two samples check and claim page 0. Its scan pin is the last
        // reference. Interrupt that detach before the first sample on page 1.
        clock.FailOnSample = failNextPage ? 3 : 0;
        var failure = RunWithPageCleanupInterrupt(table,
            () => clock.TimerClock.Advance(TimeSpan.FromSeconds(1)), () => table.ActiveCount == 1);
        if (!ReferenceEquals(failure, failNextPage ? clock.Failure : null) ||
            owner.Failures is not [ThreadInterruptedException] || table.AttachedSlotCount != 256 ||
            second.AsValueTask().IsCompleted || !clock.TimerClock.HasActiveTimerAt(later.Timestamp))
            throw new InvalidOperationException("The page interrupt escaped or masked the next deadline.", failure);
        ExpectDeadline(first);
        clock.TimerClock.Advance(TimeSpan.FromSeconds(2));
        ExpectDeadline(second);
        if (table.ActiveCount != 0 || owner.Completed != 3)
            throw new InvalidOperationException("The timer did not retire each request exactly once.");
    }

    private static void InterruptPageCleanup(PendingRequestTable table, Action cleanup, Func<bool> reached)
    {
        var failure = RunWithPageCleanupInterrupt(table, cleanup, reached);
        if (failure is not ThreadInterruptedException)
            throw new InvalidOperationException("The original page cleanup interrupt was not preserved.", failure);
    }

    private static Exception? RunWithPageCleanupInterrupt(PendingRequestTable table, Action cleanup, Func<bool> reached)
    {
        var gate = typeof(PendingRequestTable)
            .GetField("_slotsInitializationGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table)!;
        var timeout = TimeSpan.FromSeconds(5);
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try { cleanup(); }
            catch (Exception error) { failure = error; }
        })
        { IsBackground = true };

        // Observe delivery before unlocking. Otherwise a successful monitor
        // acquisition could win the race with the requested interruption.
        var delivered = false;
        void OnException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (Thread.CurrentThread == worker && args.Exception is ThreadInterruptedException)
                Volatile.Write(ref delivered, true);
        }
        AppDomain.CurrentDomain.FirstChanceException += OnException;
        try
        {
            lock (gate)
            {
                worker.Start();
                if (!SpinWait.SpinUntil(() => reached() &&
                    (worker.ThreadState & ThreadState.WaitSleepJoin) != 0, timeout))
                    throw new TimeoutException("The cleanup worker did not reach the held page gate.");
                worker.Interrupt();
                if (!SpinWait.SpinUntil(() => Volatile.Read(ref delivered), timeout))
                    throw new TimeoutException("The page gate wait was not interrupted.");
            }
            if (!worker.Join(timeout))
                throw new TimeoutException("Page cleanup failed to resume after releasing the gate.");
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= OnException; }
        return failure;
    }
}
