using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests.Runtime;

public sealed class DirectionalSizedCreditSlotTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo ReceiptOwner = typeof(ValueTask).GetField("_obj", PrivateInstance)!;
    private static readonly FieldInfo IdleSlot = typeof(StreamFlowController).GetField("_idleSizedCreditSlots", PrivateInstance)!;
    private static readonly FieldInfo SlotCharge = typeof(StreamFlowController).GetField("_chargedSizedCreditSlots", PrivateInstance)!;

    [Test]
    public async Task LongStreamBlockedQueueKeepsOrdinaryAdmissionAndAllOldReceipts()
    {
        var f = new StreamFlowController(4, 1024, 64, maxConcurrentStreams: 24);
        var pending = new ValueTask[16];
        for (ushort dir = 0; dir < pending.Length; dir++)
        {
            await Take(f, 1, dir, 4);
            pending[dir] = Take(f, 1, dir, 1);
        }
        var later = Take(f, 2, 0, 1);
        Ensure(later.IsCompletedSuccessfully && Owner(later) is Task &&
            f.PendingSendCreditWaiterCount == pending.Length, "long queues must take the unchanged ordinary path");
        await later;
        for (ushort dir = 0; dir < pending.Length; dir++)
        {
            Ensure(!pending[dir].IsCompleted, "later tail must not complete a stream-blocked predecessor");
            f.ApplyWindowUpdate(1, dir, 4);
            await pending[dir];
        }
    }

    [Test]
    public async Task OlderWaiterWokenDuringEligibilityLookupHasPriorityOverTheNewTail()
    {
        var f = new StreamFlowController(8, 16, 1024, maxConcurrentStreams: 8);
        await Take(f, 1, 1, 8);
        await Take(f, 2, 1, 8);
        var older = Take(f, 1, 2, 8);
        Ensure(!older.IsCompleted, "old direction must first wait for connection credit");
        var registration = new OutputRegistration(f, () => f.ApplyWindowUpdate(1, 1, 8));
        var tail = f.AcquireSendCreditAsync(3, 1, 4, default, allowSizedCreditSlot: false, registration);
        Ensure(registration.Reads == 1 && older.IsCompletedSuccessfully && !tail.IsCompleted,
            "the unlocked eligibility lookup cannot let a late direction steal a newly woken grant");
        await older;
        f.ApplyWindowUpdate(2, 1, 8);
        await tail;
    }

    [Test]
    public async Task ReadySiblingReturnsInlineOnlyPastIndependentlyStreamBlockedDirections()
    {
        var f = new StreamFlowController(8, 32, 1024, maxConcurrentStreams: 8);
        await Take(f, 1, 1, 8);
        var left = Take(f, 1, 1, 8);
        var right = Take(f, 1, 2, 4);
        Ensure(!left.IsCompleted && right.IsCompletedSuccessfully && Owner(right) is null &&
            f.PendingSendCreditWaiterCount == 1, "ready sibling must not buy a Task or release old credit");
        await right;
        f.ApplyWindowUpdate(1, 1, 8);
        await left;
    }

    [Test]
    public async Task ReadySiblingNeverBypassesConnectionBlockedPredecessorBehindAStreamBlockedHead()
    {
        var f = new StreamFlowController(8, 16, 1024, maxConcurrentStreams: 8);
        await Take(f, 1, 1, 8);
        var left = Take(f, 1, 1, 8); // exhausted stream; eight connection bytes remain
        var large = Take(f, 2, 1, 12); // connection credit is insufficient
        var small = Take(f, 3, 1, 4);
        Ensure(!left.IsCompleted && !large.IsCompleted && !small.IsCompleted, "connection FIFO must win");
        f.ApplyWindowUpdate(1, 1, 8);
        await left;
        Ensure(!small.IsCompleted, "smaller tail bypassed older connection wait");
        f.ApplyWindowUpdate(1, 1, 8);
        await large;
        await small;
    }

    [Test]
    public void GrantBatchDoesNotMakeYWaitForOldXCancellationCallback()
    {
        var flow = new StreamFlowController(8, 8, 1024, maxConcurrentStreams: 8);
        var cts = new CancellationTokenSource();
        var marked = new ManualResetEventSlim();
        // Z owns the entire connection window. Distinct X and Y are both queued
        // against the same shared-credit grant, with their own directional slots.
        Take(flow, 1, 1, 8).GetAwaiter().GetResult();
        var x = Take(flow, 2, 1, 4, cts.Token);
        var y = Take(flow, 3, 1, 4);
        var oldX = Owner(x);
        var oldY = Owner(y);
        Ensure(!x.IsCompleted && !y.IsCompleted && flow.PendingSendCreditWaiterCount == 2 &&
               oldX is IValueTaskSource && oldY is IValueTaskSource && !ReferenceEquals(oldX, oldY),
               "X and Y must actually wait as two directions in one FIFO");
        // The newer marker exits before the real credit callback, which then
        // blocks trying to enter the test-held flow gate. No callback is mocked.
        var mark = cts.Token.UnsafeRegister(static state => ((ManualResetEventSlim)state!).Set(), marked);
        var cancel = new Thread(cts.Cancel) { IsBackground = true };
        var gate = (Lock)typeof(StreamFlowController).GetField("_gate", PrivateInstance)!.GetValue(flow)!;
        ValueTask next = default, last = default;
        Exception? fault = null;
        var publisher = new Thread(() =>
        {
            try
            {
                using (gate.EnterScope())
                {
                    cancel.Start();
                    Ensure(marked.Wait(Bound) && SpinWait.SpinUntil(
                        () => (cancel.ThreadState & ThreadState.WaitSleepJoin) != 0, Bound),
                        "the actual old X cancellation callback did not reach the flow gate");
                    // The one update grants both X and Y. Disposing X's old
                    // registration synchronously before publication would block Y.
                    flow.ApplyWindowUpdate(1, 1, 8);
                    Ensure(x.IsCompletedSuccessfully && y.IsCompletedSuccessfully && cancel.IsAlive,
                        "a live old X callback must not stop same-batch Y publication");
                    x.GetAwaiter().GetResult();
                    y.GetAwaiter().GetResult();
                    Ensure(flow.SendConnectionCredit == 0 && flow.PendingSendCreditWaiterCount == 0,
                        "each granted item debits four bytes exactly once");
                    // Probe two borrowers so testing just the idle-list head
                    // cannot miss a prematurely cached X behind Y.
                    next = Take(flow, 4, 1, 4);
                    last = Take(flow, 5, 1, 4);
                    Ensure(Owner(next) is IValueTaskSource && Owner(last) is IValueTaskSource &&
                           !ReferenceEquals(oldX, Owner(next)) && !ReferenceEquals(oldX, Owner(last)),
                        "X must not reenter the idle cache before its old callback retires");
                }
            }
            catch (Exception error) { fault = error; }
        })
        { IsBackground = true };
        publisher.Start();
        Ensure(publisher.Join(Bound), "credit publication blocked behind X registration retirement");
        if (fault is not null) throw new InvalidOperationException("batched grant failed", fault);
        Ensure(cancel.Join(Bound), "X callback did not retire after releasing the flow gate");
        mark.Dispose();
        cts.Dispose();
        marked.Dispose();

        Ensure(!next.IsCompleted && !last.IsCompleted && flow.PendingSendCreditWaiterCount == 2 &&
               flow.SendConnectionCredit == 0, "X's old callback cannot cancel successors or refund X's grant");
        flow.ApplyWindowUpdate(2, 1, 4);
        Ensure(next.IsCompletedSuccessfully && !last.IsCompleted && flow.SendConnectionCredit == 0,
            "X's sole wire refund must unblock exactly the next direction");
        next.GetAwaiter().GetResult();
        flow.ApplyWindowUpdate(3, 1, 4);
        Ensure(last.IsCompletedSuccessfully && flow.SendConnectionCredit == 0,
            "Y's sole wire refund must unblock exactly the following direction");
        last.GetAwaiter().GetResult();
        flow.ApplyWindowUpdate(4, 1, 4);
        flow.ApplyWindowUpdate(5, 1, 4);
        for (long request = 1; request <= 5; request++)
            flow.CompleteSendStream(request, 1);
        Ensure(flow.SendConnectionCredit == 8 && flow.PendingSendCreditWaiterCount == 0 &&
               flow.ActiveSendStreamCount == 0 && flow.RetainedSendStreamCount == 0,
               "all five original directions and their actual credit must physically drain");
    }

    [Test]
    public async Task RentOnlyForRealWaitAndKeepConnectionFifo()
    {
        var flow = new StreamFlowController(2, 4, 1024);
        var registration = new OutputRegistration(flow);
        await flow.AcquireSendCreditAsync(1, 1, 2, default, allowSizedCreditSlot: false, registration);
        Ensure(registration.Reads == 0 && Charged(flow) == 0,
            "immediate acquisition must not resolve the output registration or rent");
        var streamBlocked = flow.AcquireSendCreditAsync(1, 1, 2, default, allowSizedCreditSlot: false, registration);
        Ensure(registration.Reads == 1 && Owner(streamBlocked) is IValueTaskSource && !streamBlocked.IsCompleted,
            "a genuinely stream-credit-blocked static output must resolve the registration and rent");
        var independent = Take(flow, 1, 2, 1);
        Ensure(independent.IsCompletedSuccessfully && Charged(flow) == 1,
            "an independent same-turn grant must skip the stream-blocked head without renting");
        await independent;

        var connectionBlocked = Take(flow, 2, 1, 2);
        var tail = Take(flow, 3, 1, 1);
        Ensure(!tail.IsCompleted && !connectionBlocked.IsCompleted && flow.PendingSendCreditWaiterCount == 3,
            "a one-byte tail must not bypass a connection-blocked two-byte waiter");
        flow.ApplyWindowUpdate(1, 2, 1);
        Ensure(connectionBlocked.IsCompletedSuccessfully && !tail.IsCompleted && !streamBlocked.IsCompleted,
            "independent grant must follow existing connection FIFO");
        await connectionBlocked;
        flow.ApplyWindowUpdate(2, 1, 2);
        await tail;
        flow.ApplyWindowUpdate(3, 1, 1);
        flow.ApplyWindowUpdate(1, 1, 2);
        await streamBlocked;
        flow.ApplyWindowUpdate(1, 1, 2);
        flow.CompleteSendStream(1, 1);
        flow.CompleteSendStream(1, 2);
        flow.CompleteSendStream(2, 1);
        flow.CompleteSendStream(3, 1);
        Drained(flow);

        var racing = new StreamFlowController(4, 4, 1024);
        await Take(racing, 1, 1, 4);
        var duringLookup = new OutputRegistration(racing, () => racing.ApplyWindowUpdate(1, 1, 4));
        var ready = racing.AcquireSendCreditAsync(1, 1, 4, default, allowSizedCreditSlot: false, duringLookup);
        Ensure(duringLookup.Reads == 1 && ready.IsCompletedSuccessfully && Charged(racing) == 0 &&
               racing.SendConnectionCredit == 0, "credit granted during lookup must be reserved once without renting");
        await ready;
        racing.ApplyWindowUpdate(1, 1, 4);
        racing.CompleteSendStream(1, 1);
        Drained(racing);

        await Take(racing, 2, 1, 4);
        using var canceled = new CancellationTokenSource();
        var cancelOnLookup = new OutputRegistration(racing, () =>
        {
            racing.ApplyWindowUpdate(2, 1, 4);
            canceled.Cancel();
        });
        ValueTask? unexpected = null;
        try
        {
            unexpected = racing.AcquireSendCreditAsync(2, 1, 4, canceled.Token,
                allowSizedCreditSlot: false, cancelOnLookup);
        }
        catch (OperationCanceledException error) when (error.CancellationToken == canceled.Token) { }
        Ensure(unexpected is null && cancelOnLookup.Reads == 1 && Charged(racing) == 0 &&
               racing.SendConnectionCredit == 4, "cancellation during lookup must not consume available credit");
        racing.CompleteSendStream(2, 1);
        Drained(racing);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ParallelOrUnconsumedReceiptKeepsTheTaskPath(bool publishBeforeOverlap)
    {
        var flow = new StreamFlowController(4, 4, 1024);
        await Take(flow, 1, 1, 4);
        var first = Take(flow, 1, 1, 4);
        var slot = Owner(first);
        Ensure(slot is IValueTaskSource && !first.IsCompleted, "expected a real source-backed wait");
        if (publishBeforeOverlap)
            flow.ApplyWindowUpdate(1, 1, 4);
        Ensure(first.IsCompleted == publishBeforeOverlap && IdleSlot.GetValue(flow) is null,
            "notification alone must not return the slot");
        var parallel = Take(flow, 1, 1, 4);
        Ensure(Owner(parallel) is Task && !parallel.IsCompleted, "overlap must never reset a pending or unread receipt");
        if (!publishBeforeOverlap)
            flow.ApplyWindowUpdate(1, 1, 4);
        await first;
        Ensure(ReferenceEquals(IdleSlot.GetValue(flow), slot), "consuming the successful receipt must return the slot");
        flow.ApplyWindowUpdate(1, 1, 4);
        Ensure(parallel.IsCompletedSuccessfully, "the overlapping Task must retain its admitted result");
        var later = Take(flow, 1, 1, 4);
        Ensure(Owner(later) is Task && !later.IsCompleted, "a direction with a live Task cannot resume source reuse");
        await parallel;
        flow.ApplyWindowUpdate(1, 1, 4);
        await later;
        flow.ApplyWindowUpdate(1, 1, 4);
        flow.CompleteSendStream(1, 1);
        Drained(flow);
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(1, false)]
    [Arguments(2, true)]
    public void ConsumedHandoffWaitsForOldPublisherWithoutChangingFifo(int cap, bool stop)
    {
        var flow = new StreamFlowController(4, 4, 1024, maxConcurrentStreams: cap);
        using var cancellation = new CancellationTokenSource();
        using var post = new HeldCompletionPost();
        Take(flow, 1, 1, 4).GetAwaiter().GetResult();
        var previous = Take(flow, 1, 1, 4, cancellation.Token);
        var oldSlot = Owner(previous);
        Ensure(oldSlot is IValueTaskSource && !previous.IsCompleted, "the first receipt must really wait");

        var consumed = 0;
        var context = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(post);
            previous.GetAwaiter().UnsafeOnCompleted(() =>
            {
                previous.GetAwaiter().GetResult();
                consumed++;
            });
        }
        finally { SynchronizationContext.SetSynchronizationContext(context); }

        Exception? publisherError = null;
        var publisher = new Thread(() =>
        {
            try { flow.ApplyWindowUpdate(1, 1, 4); }
            catch (Exception error) { publisherError = error; }
        })
        { IsBackground = true };
        ValueTask pending = default;
        publisher.Start();
        try
        {
            // SetResult has made its result visible but cannot return from Post yet.
            Ensure(post.Entered.Wait(Bound) && previous.IsCompletedSuccessfully,
                "the result must be visible before the publisher exits");
            post.Consume();
            Ensure(consumed == 1 && Charged(flow) == 1 && IdleSlot.GetValue(flow) is null,
                "the consumed but still publishing slot must remain charged");

            pending = Take(flow, 1, 1, 4);
            var nextSlot = Owner(pending);
            Ensure(!pending.IsCompleted && flow.PendingSendCreditWaiterCount == 1 &&
                   !ReferenceEquals(nextSlot, oldSlot) && flow.SendConnectionCredit == 0,
                "the next wait must not reuse the old source or invent credit");
            Ensure(cap == 1 ? nextSlot is Task && Charged(flow) == 1 :
                   nextSlot is IValueTaskSource && Charged(flow) == 2,
                "only existing capacity permits a replacement slot");
            cancellation.Cancel();
            Ensure(!pending.IsCompleted, "old cancellation cannot complete the replacement");

            if (stop)
            {
                var failure = new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "stop during consumed handoff");
                flow.Complete(failure);
                Ensure(ReferenceEquals(FailureOf(pending).GetAwaiter().GetResult(), failure) &&
                       Charged(flow) == 1 && IdleSlot.GetValue(flow) is null &&
                       flow.PendingSendCreditWaiterCount == 0,
                    "stop leaves only the publisher pin and preserves the replacement's error");
            }
            else if (cap == 2)
            {
                var tail = Take(flow, 2, 1, 4);
                flow.ApplyWindowUpdate(1, 1, 4);
                Ensure(pending.IsCompletedSuccessfully && !tail.IsCompleted && flow.SendConnectionCredit == 0,
                    "the head must take this credit exactly once without admitting the tail");
                pending.GetAwaiter().GetResult();
                flow.ApplyWindowUpdate(1, 1, 4);
                Ensure(tail.IsCompletedSuccessfully && flow.SendConnectionCredit == 0,
                    "only the next returned credit can admit the tail");
                tail.GetAwaiter().GetResult();
                flow.ApplyWindowUpdate(2, 1, 4);
                flow.CompleteSendStream(1, 1);
                flow.CompleteSendStream(2, 1);
                Drained(flow);

                // The exact same key now points to a newer send-state lease.
                Take(flow, 1, 1, 4).GetAwaiter().GetResult();
                pending = Take(flow, 1, 1, 4);
                Ensure(ReferenceEquals(Owner(pending), nextSlot) && !pending.IsCompleted,
                    "the newer direction must use the replacement, not the old publisher");
            }
        }
        finally
        {
            post.Release.Set();
            Ensure(publisher.Join(Bound) && publisherError is null, $"publisher did not retire: {publisherError}");
        }

        if (stop)
        {
            Ensure(Charged(flow) == 0 && IdleSlot.GetValue(flow) is null,
                "the late publisher cannot repopulate a stopped session");
            return;
        }

        Ensure(ReferenceEquals(IdleSlot.GetValue(flow), oldSlot) && !pending.IsCompleted &&
               flow.PendingSendCreditWaiterCount == 1 && flow.SendConnectionCredit == 0,
            "late retirement returns only its slot, never the newer direction's debit");
        flow.ApplyWindowUpdate(1, 1, 4);
        pending.GetAwaiter().GetResult();
        flow.ApplyWindowUpdate(1, 1, 4);
        flow.CompleteSendStream(1, 1);
        Drained(flow);
    }

    [Test]
    public async Task ConsumedSlotCanBeReusedAcrossDirectionsBeforeOldPhysicalCreditReturns()
    {
        var flow = new StreamFlowController(4, 4, 1024);
        using var oldCancellation = new CancellationTokenSource();
        await Take(flow, 10, 1, 4);
        var first = Take(flow, 10, 1, 4, oldCancellation.Token);
        var slot = Owner(first);
        flow.ApplyWindowUpdate(10, 1, 4);
        await first;
        var serial = Take(flow, 10, 1, 4);
        Ensure(slot is IValueTaskSource && ReferenceEquals(slot, Owner(serial)) && !serial.IsCompleted,
            "consecutive real waits in one direction must use the same slot");
        flow.ApplyWindowUpdate(10, 1, 4);
        await serial;
        var other = Take(flow, 10, 2, 4);
        Ensure(ReferenceEquals(slot, Owner(other)) && !other.IsCompleted && Charged(flow) == 1,
            "a consumed receipt must return the actual slot for another direction");
        oldCancellation.Cancel();
        flow.CompleteSendStream(10, 1);
        Ensure(!other.IsCompleted && flow.SendConnectionCredit == 0 && flow.RetainedSendStreamCount == 2,
            "old cancellation and the terminal tombstone must not change the borrowed slot or physical debit");
        flow.ApplyWindowUpdate(10, 1, 4);
        await other;
        flow.ApplyWindowUpdate(10, 2, 4);
        flow.CompleteSendStream(10, 2);
        Drained(flow);
    }

    [Test]
    public async Task RetiredDirectionCannotRearmAnUnconsumedOldReceipt()
    {
        var flow = new StreamFlowController(4, 4, 1024);
        await Take(flow, 5, 1, 4);
        var old = Take(flow, 5, 1, 4);
        var oldSlot = Owner(old);
        flow.ApplyWindowUpdate(5, 1, 4);
        flow.ApplyWindowUpdate(5, 1, 4);
        flow.CompleteSendStream(5, 1);
        Drained(flow);
        Ensure(Charged(flow) == 1 && IdleSlot.GetValue(flow) is null, "a detached unread receipt still counts against the cap");

        // The exact same key now rents the controller's recycled SendState with a new lease.
        await Take(flow, 5, 1, 4);
        var next = Take(flow, 5, 1, 4);
        Ensure(Owner(next) is IValueTaskSource && !ReferenceEquals(oldSlot, Owner(next)) && Charged(flow) == 2,
            "a retired but unread slot must not back a new direction lease");
        await old;
        Ensure(!next.IsCompleted && Charged(flow) == 1 && IdleSlot.GetValue(flow) is null &&
               flow.SendConnectionCredit == 0 && flow.PendingSendCreditWaiterCount == 1,
            "consuming an old receipt must release only its own charge, not the newer waiter or debit");
        flow.ApplyWindowUpdate(5, 1, 4);
        await next;
        flow.ApplyWindowUpdate(5, 1, 4);
        flow.CompleteSendStream(5, 1);
        Drained(flow);
    }

    [Test]
    public async Task CancellationWinsWithItsOwnTokenAndNeverRefundsAnEarlierDebit()
    {
        var flow = new StreamFlowController(4, 4, 1024);
        using var cts = new CancellationTokenSource();
        await Take(flow, 1, 1, 4);
        var canceled = Take(flow, 1, 1, 4, cts.Token);
        cts.Cancel();
        Ensure(await FailureOf(canceled) is OperationCanceledException error && error.CancellationToken == cts.Token &&
               flow.SendConnectionCredit == 0 && flow.PendingSendCreditWaiterCount == 0,
            "cancellation must preserve the token and leave the earlier wire debit intact");
        Ensure(Charged(flow) == 0 && IdleSlot.GetValue(flow) is null, "a canceled receipt must never be cached");
        var next = Take(flow, 1, 1, 4);
        Ensure(!next.IsCompleted && !ReferenceEquals(Owner(canceled), Owner(next)), "a canceled slot must not back its successor");
        flow.ApplyWindowUpdate(1, 1, 4);
        await next;
        flow.ApplyWindowUpdate(1, 1, 4);
        flow.CompleteSendStream(1, 1);
        Drained(flow);
    }

    [Test]
    public async Task GrantDiscardsSlotIfActualCancellationCallbackOutlivesIt()
    {
        var flow = new StreamFlowController(4, 4, 1024);
        using var cts = new CancellationTokenSource();
        using var marker = new ManualResetEventSlim();
        await Take(flow, 1, 1, 4);
        var first = Take(flow, 1, 1, 4, cts.Token);
        // CTS invokes the newer marker first. After that callback exits, the only
        // blocking work is the true credit callback trying to enter the held flow lock.
        using var mark = cts.Token.UnsafeRegister(static s => ((ManualResetEventSlim)s!).Set(), marker);
        var cancel = new Thread(cts.Cancel) { IsBackground = true };
        var gate = (Lock)typeof(StreamFlowController).GetField("_gate", PrivateInstance)!.GetValue(flow)!;
        ValueTask next;
        try
        {
            using (gate.EnterScope())
            {
                cancel.Start();
                Ensure(marker.Wait(Bound) && SpinWait.SpinUntil(
                    () => (cancel.ThreadState & ThreadState.WaitSleepJoin) != 0, Bound),
                    "the real old cancellation callback did not reach the flow lock");
                flow.ApplyWindowUpdate(1, 1, 4);
                first.GetAwaiter().GetResult();
                Ensure(IdleSlot.GetValue(flow) is null && Charged(flow) == 0,
                    "a successful grant must not cache the slot while its old callback is active");
                next = Take(flow, 1, 2, 4);
                Ensure(Owner(next) is IValueTaskSource && !ReferenceEquals(Owner(first), Owner(next)),
                    "the successor must use a different slot while the callback is active");
            }
        }
        finally
        {
            Ensure(cancel.Join(Bound), "late callback did not retire after lock release");
        }
        Ensure(!next.IsCompleted && flow.PendingSendCreditWaiterCount == 1 && flow.SendConnectionCredit == 0,
            "the late callback must not cancel or refund the new direction");
        flow.ApplyWindowUpdate(1, 1, 4);
        await next;
        flow.ApplyWindowUpdate(1, 2, 4);
        flow.CompleteSendStream(1, 1);
        flow.CompleteSendStream(1, 2);
        Drained(flow);
    }

    [Test]
    public async Task UnconsumedRetiredSlotsCountAgainstBoundAndStopClearsCache()
    {
        const int cap = 32;
        var flow = new StreamFlowController(4, 4, 1024, maxConcurrentStreams: 64);
        var retired = new ValueTask[cap];
        for (var i = 0; i < cap; i++)
        {
            await Take(flow, 5, 1, 4);
            retired[i] = Take(flow, 5, 1, 4);
            Ensure(Owner(retired[i]) is IValueTaskSource && !retired[i].IsCompleted, "within cap must use a pending source");
            flow.ApplyWindowUpdate(5, 1, 4);
            flow.ApplyWindowUpdate(5, 1, 4);
            flow.CompleteSendStream(5, 1);
        }
        Drained(flow);
        await Take(flow, 6, 1, 4);
        var fallback = Take(flow, 6, 1, 4);
        Ensure(Owner(fallback) is Task && Charged(flow) == cap, "unread detached grants must not bypass the cap");
        foreach (var receipt in retired)
            await receipt;
        Ensure(Charged(flow) == 0, "all retired charges should leave on consumption");
        var next = Take(flow, 6, 2, 4);
        Ensure(Owner(next) is IValueTaskSource && Charged(flow) == 1, "capacity should be back for another direction");
        flow.ApplyWindowUpdate(6, 1, 4);
        await fallback;
        flow.ApplyWindowUpdate(6, 1, 4);
        await next;
        Ensure(IdleSlot.GetValue(flow) is not null, "the successful source must be in the idle cache");
        var stopped = Take(flow, 6, 2, 4);
        var waiting = Take(flow, 7, 2, 4);
        var otherSession = new StreamFlowController(4, 4, 1024, maxConcurrentStreams: 64);
        await Take(otherSession, 6, 2, 4);
        var independent = Take(otherSession, 6, 2, 4);
        Ensure(Owner(independent) is IValueTaskSource && !ReferenceEquals(Owner(independent), Owner(stopped)),
            "identical wire direction keys in different sessions must not share a slot");
        flow.ApplyWindowUpdate(6, 2, 4);
        await stopped;
        Ensure(IdleSlot.GetValue(flow) is not null && !waiting.IsCompleted, "stop must face an idle slot and a pending slot");
        var failure = new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "slot stop proof");
        flow.Complete(failure);
        Ensure(ReferenceEquals(await FailureOf(waiting), failure) && IdleSlot.GetValue(flow) is null &&
               Charged(flow) == 0 && flow.PendingSendCreditWaiterCount == 0,
            "stop must detach pending leases and clear idle slots; old receipt keeps its exact error");
        Ensure(!independent.IsCompleted && otherSession.PendingSendCreditWaiterCount == 1,
            "stopping the first session must not affect the other one");
        otherSession.ApplyWindowUpdate(6, 2, 4);
        await independent;
        otherSession.ApplyWindowUpdate(6, 2, 4);
        otherSession.CompleteSendStream(6, 2);
        Drained(otherSession);
    }

    [Test]
    public async Task SlotCanBeReusedWhileOldSizedSendOwnsItsWriterAndSnapshot()
    {
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "directional-credit-slot-frame", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.FlowControl,
            streamReceiveWindowBytes: 4, connectionReceiveWindowBytes: 4);
        var flow = ((RpcSessionProtocolState)typeof(RpcSession)
            .GetField("_protocolState", PrivateInstance)!.GetValue(session)!).FlowController!;
        var clock = new ManualTimeProvider();
        var budget = TimeSpan.FromSeconds(1);
        var deadline = RpcDeadline.Create(budget, clock);
        using var codec = new HeldSizedCodec();
        await Take(flow, 72, 1, 4);
        var send = session.SendClientStreamChunkAsync(73, 1, 7, codec, codec, deadline, clock,
            CancellationToken.None, RpcSession.ClientSizedCreditMode<int>.ForSerialGeneratedProducer(true)).AsTask();
        ValueTask next;
        try
        {
            Ensure(!send.IsCompleted && flow.PendingSendCreditWaiterCount == 1 && Charged(flow) == 1,
                "the real structural send must suspend on the credit slot");
            flow.ApplyWindowUpdate(72, 1, 4);
            flow.CompleteSendStream(72, 1);
            await codec.Entered.Task.WaitAsync(Bound);
            var slot = IdleSlot.GetValue(flow);
            next = Take(flow, 73, 2, 4);
            Ensure(slot is IValueTaskSource && ReferenceEquals(slot, Owner(next)) && !next.IsCompleted &&
                   !send.IsCompleted && codec.Releases == 0 && flow.SendConnectionCredit == 0,
                "a new direction may borrow the consumed slot, but not the old writer, snapshot or wire debit");
            clock.Advance(budget);
        }
        finally
        {
            codec.Release.Set();
        }

        Ensure(await FailureOf(new ValueTask(send.WaitAsync(Bound))) is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } &&
               codec.Releases == 1 && session.QueuedSendBytes == 0,
            "the old physical send must fail with the original deadline, release its snapshot once and not publish");
        await next.AsTask().WaitAsync(Bound);
        Ensure(flow.SendConnectionCredit == 0, "the new direction must own exactly the failed send's refunded bytes");
        flow.CompleteSendStream(73, 1);
        flow.ReturnUnsentCredit(73, 2, 4);
        flow.CompleteSendStream(73, 2);
        Drained(flow);
        await output.Reader.CompleteAsync();
        await input.Writer.CompleteAsync();
    }

    private static object? Owner(ValueTask receipt) => ReceiptOwner.GetValue(receipt);
    private static int Charged(StreamFlowController flow) => (int)SlotCharge.GetValue(flow)!;
    private static ValueTask Take(StreamFlowController flow, long request, ushort direction, int bytes,
        CancellationToken token = default) => flow.AcquireSendCreditAsync(request, direction, bytes, token, allowSizedCreditSlot: true);

    private static async Task<Exception?> FailureOf(ValueTask receipt)
    {
        try { await receipt; return null; }
        catch (Exception error) { return error; }
    }

    private static void Drained(StreamFlowController flow) =>
        Ensure(flow.SendConnectionCredit == 4 && flow.PendingSendCreditWaiterCount == 0 &&
               flow.ActiveSendStreamCount == 0 && flow.RetainedSendStreamCount == 0,
            "all wire credit, pending work and direction state must retire");

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class OutputRegistration(StreamFlowController flow, Action? onRead = null) : IGeneratedOutputCreditRegistration
    {
        internal int Reads { get; private set; }

        public bool IsStaticRegistration
        {
            get
            {
                var gate = (Lock)typeof(StreamFlowController).GetField("_gate", PrivateInstance)!.GetValue(flow)!;
                Ensure(!gate.IsHeldByCurrentThread, "the output registration must resolve outside the flow gate");
                Reads++;
                onRead?.Invoke();
                return true;
            }
        }
    }

    private sealed class HeldCompletionPost : SynchronizationContext, IDisposable
    {
        private SendOrPostCallback? _callback;
        private object? _state;
        internal readonly ManualResetEventSlim Entered = new();
        internal readonly ManualResetEventSlim Release = new();

        public override void Post(SendOrPostCallback callback, object? state)
        {
            Ensure(Interlocked.CompareExchange(ref _callback, callback, null) is null, "unexpected second continuation");
            _state = state;
            Entered.Set();
            Ensure(Release.Wait(Bound), "test did not release the blocked publisher");
        }

        internal void Consume() =>
            (Interlocked.Exchange(ref _callback, null) ?? throw new InvalidOperationException("no captured continuation"))(_state);

        public void Dispose()
        {
            Entered.Dispose();
            Release.Dispose();
        }
    }

    private sealed class HeldSizedCodec : IRpcCodec<int>, IRpcSizedCodec<int>, IDisposable
    {
        private sealed class Snapshot : IRpcSizedCodecSnapshot;
        public IRpcSizedCodecSnapshot PreparedSnapshot { get; } = new Snapshot();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public int Releases;
        public bool CanExactSize => true;
        public bool TryGetEncodedSize(in int value, out int size) { size = sizeof(int); return true; }
        public bool TryGetEncodedSize(in int value, out int size, out IRpcSizedCodecSnapshot? snapshot)
        {
            snapshot = PreparedSnapshot;
            return TryGetEncodedSize(value, out size);
        }
        public void SerializeSized(in int value, IBufferWriter<byte> buffer, int size, IRpcSizedCodecSnapshot? snapshot)
        {
            Ensure(ReferenceEquals(snapshot, PreparedSnapshot), "serialized snapshot changed ownership");
            Entered.SetResult();
            Ensure(Release.Wait(Bound), "physical serialization was not released");
            BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(size), value);
            buffer.Advance(size);
        }
        public void ReleaseSnapshot(IRpcSizedCodecSnapshot? snapshot)
        {
            Ensure(ReferenceEquals(snapshot, PreparedSnapshot), "released snapshot changed ownership");
            Interlocked.Increment(ref Releases);
        }
        public void Serialize(in int value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
        public int Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
        public void Dispose() => Release.Dispose();
    }
}
