using System.Linq;
using SharpLink.Client;

namespace SharpLink.UnitTests.Runtime;

public class PendingRequestTableStorageTests
{
    private static readonly ReadOnlySequence<byte> SValue = new(new byte[] { 42, 0, 0, 0 });

    [Test]
    public void IdleTableShouldNotMaterializePages()
    {
        using var table = PendingRequestTableTestFixture.Create(65_536);
        Ensure(table.Capacity == 65_536, "logical capacity must remain unchanged");
        Ensure(!table.SlotsMaterialized, "idle construction must not allocate the full slot array");
        Ensure(table.Count == 0 && table.ActiveCount == 0, "idle counts must remain zero");
    }

    [Test]
    public void ReadOnlyLookupsShouldNotMaterializePages()
    {
        using var table = PendingRequestTableTestFixture.Create(65_536);
        const long missingId = 700;
        Ensure(!table.Contains(missingId), "contains should reject a missing request");
        Ensure(!table.TryComplete(missingId, PendingCallCompletionReason.UserCancellation),
            "terminal lookup should reject a missing request");
        Ensure(table.GetProducerCancellationToken(missingId).IsCancellationRequested,
            "producer token lookup should preserve the missing-call contract");
        Ensure(!table.SlotsMaterialized, "read-only lookups must not allocate pages");
    }

    [Test]
    public async Task SerialRegistrationsShouldNotMaterializePages()
    {
        using var table = PendingRequestTableTestFixture.Create(65_536);
        for (var index = 0; index < 8; index++)
        {
            var operation = table.Rent<int>(out var id);
            Ensure(table.Count == 1 && table.ActiveCount == 1, "registration must publish exactly once");
            await FinishResponseAsync(table, id, operation);
            Ensure(!table.SlotsMaterialized, "serial use must not allocate the full array");
            Ensure(table.Count == 0 && table.ActiveCount == 0, "completion must release capacity exactly once");
        }
    }

    [Test]
    public async Task OriginalRequestShouldExpireAfterOverlappingRequestPromotesStorage()
    {
        var clock = new ManualTimeProvider();
        using var table = PendingRequestTableTestFixture.Create(timeProvider: clock);
        var delay = TimeSpan.FromMilliseconds(10);
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(delay, clock), CancellationToken.None, out var firstId);
        var second = table.Rent<int>(out var secondId);
        Ensure(table.SlotsMaterialized && table.Contains(firstId) && table.Contains(secondId),
            "promotion must publish the new request without moving or losing the original");
        Ensure(table.AttachedSlotCount == 256 && table.DeadlineSlotSpan == 257,
            "the live inline request must still be included in deadline scans");
        await FinishResponseAsync(table, secondId, second);

        clock.Advance(delay - TimeSpan.FromTicks(1));
        Ensure(table.Contains(firstId), "the original deadline must not complete early");
        clock.Advance(TimeSpan.FromTicks(1));
        var failure = await CaptureExceptionAsync(first.AsValueTask().AsTask());
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
            "the deadline scheduler must still reach the original inline request");
        Ensure(table.Count == 0 && table.ActiveCount == 0 && table.SlotsMaterialized,
            "promotion remains in place and releases exactly the two reservations");
    }

    [Test]
    public async Task OriginalCancellationShouldNotAffectPromotedRequest()
    {
        using var table = PendingRequestTableTestFixture.Create(2);
        using var cancellation = new CancellationTokenSource();
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            default, cancellation.Token, out var firstId);
        var second = table.Rent<int>(out var secondId);
        cancellation.Cancel();
        var failure = await CaptureExceptionAsync(first.AsValueTask().AsTask());
        Ensure(failure is OperationCanceledException { CancellationToken: var token } && token == cancellation.Token,
            "the original cancellation must be delivered to its own operation");
        Ensure(!table.Contains(firstId) && table.Contains(secondId),
            "inline completion must not remove the paged call");
        var third = table.Rent<int>(out var thirdId);
        Ensure(table.DeadlineSlotSpan == table.Capacity,
            "the next registration must settle on the paged route after the inline request exits");
        Ensure(((firstId >> 1) & 1) == ((thirdId >> 1) & 1), "the old ring index must be available again");
        Ensure(!table.TryComplete(firstId, PendingCallCompletionReason.ConnectionClosed),
            "the old full ID must not claim the newly registered call in the same ring index");
        await FinishResponseAsync(table, secondId, second);
        await FinishResponseAsync(table, thirdId, third);
        Ensure(table.Count == 0 && table.ActiveCount == 0, "all reservations must be released");
    }

    [Test]
    public async Task ConcurrentFirstUseShouldPublishAllCalls()
    {
        const int count = 32;
        using var table = PendingRequestTableTestFixture.Create(65_536);
        var ids = new long[count];
        var operations = new RpcRequestOperation<int>[count];
        Parallel.For(0, count, i => operations[i] = table.Rent<int>(out ids[i]));
        Ensure(table.SlotsMaterialized, "concurrent first use must converge on one published directory");
        Ensure(table.Count == count && table.ActiveCount == count, "all reserved calls must publish");
        for (var i = 0; i < count; i++)
            await CompleteForCleanup(table, ids[i], operations[i]);
        Ensure(table.ActiveCount == 0, "concurrent cleanup must release every reservation");
    }

    [Test]
    [Arguments(8, 1, 1)]
    [Arguments(2048, 1, 8)]
    [Arguments(65536, 16, 16)]
    [Arguments(1048576, 256, 16)]
    public async Task OnlyTouchedDirectoryGroupsAreAllocated(int capacity, int roots, int entries)
    {
        using var table = PendingRequestTableTestFixture.Create(capacity);
        var first = table.Rent<int>(out var firstId);
        Ensure(PendingRequestTableTestFixture.DirectoryShape(table) == (0, 0),
            "a serial request materialized the root");
        var second = table.Rent<int>(out var secondId);
        Ensure(!table.Contains(2L * capacity - 1) && table.Count == 2 &&
            PendingRequestTableTestFixture.DirectoryShape(table) == (roots, entries),
            "a lookup or scan allocated an unused group");
        await FinishResponseAsync(table, firstId, first);
        await FinishResponseAsync(table, secondId, second);
        table.TrimIdlePageReserve();
        table.TrimIdlePageReserve();
        Ensure(table.AttachedSlotCount == 0 &&
            PendingRequestTableTestFixture.DirectoryShape(table) == (roots, entries),
            "empty page retirement changed the published group directory");
    }

    [Test]
    public async Task SparseGroupScanMustSkipHolesAndEnforceGoAwayAndDeadline()
    {
        var clock = new ManualTimeProvider();
        using var table = PendingRequestTableTestFixture.Create(timeProvider: clock);
        var inline = table.Rent<int>(out var inlineId);
        var first = table.Rent<int>(out var firstId);
        await FinishResponseAsync(table, inlineId, inline);
        for (var i = 0; i < 8192; i++)
            table.AllocateRequestId();
        var delay = TimeSpan.FromMilliseconds(50);
        var middle = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(delay, clock), default, out var middleId);
        for (var i = 0; i < 8192; i++)
            table.AllocateRequestId();
        var last = table.Rent<int>(out _);
        Ensure(table.Count == 3 && PendingRequestTableTestFixture.DirectoryShape(table) == (16, 48),
            "sparse registrations did not materialize exactly three groups");
        var error = new SharpLinkException(SharpLinkErrorCode.Unavailable, "go away");
        table.ApplyGoAway((ulong)middleId, error);
        Ensure(ReferenceEquals(await CaptureExceptionAsync(last.AsValueTask().AsTask()), error),
            "the GoAway scan skipped a live group after a gap");
        clock.Advance(delay);
        Ensure(await CaptureExceptionAsync(middle.AsValueTask().AsTask()) is
            SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded }, "deadline scan skipped a group");
        await FinishResponseAsync(table, firstId, first);
        Ensure(table.Count == 0 && PendingRequestTableTestFixture.DirectoryShape(table) == (16, 48),
            "a scan grew the directory or lost a call");
    }

    [Test]
    public async Task SparsePageReuseShouldSurviveAnEntireRingWithTwoLongCalls()
    {
        using var table = PendingRequestTableTestFixture.Create();
        var first = table.Rent<int>(out var firstId);
        var second = table.Rent<int>(out var secondId);
        var pinned = PendingRequestTableTestFixture.CapturePage(table, 0);
        Ensure(pinned?.Length == 256 && table.AttachedSlotCount == 256, "overlap should open one small page");
        Ensure(!table.Contains(700) && !table.TryComplete(700, PendingCallCompletionReason.ConnectionClosed) &&
            table.AttachedSlotCount == 256, "a missing ID must not open its page");

        Array? rolling = null;
        long previous = 0;
        for (var page = 1; page < table.Capacity / 256; page++)
        {
            // Non-pending one-way IDs can leave gaps between adjacent pending calls.
            var target = page * 256L + 2;
            while ((table.AllocateRequestId() >> 1) < target - 1) { }
            var current = table.Rent<int>(out var id);
            var cells = PendingRequestTableTestFixture.CapturePage(table, page);
            rolling ??= cells;
            Ensure((id >> 1) == target && cells is not null && ReferenceEquals(rolling, cells),
                "an empty page must be reusable without allocating at every boundary");
            Ensure(table.AttachedSlotCount == 512 && table.Count == 3 && table.ActiveCount == 3,
                "walking the entire ring must leave only the two occupied pages");
            Ensure(!table.TryComplete(previous, PendingCallCompletionReason.ConnectionClosed),
                "a delayed terminal must not claim a page reused at the same offset");
            await FinishResponseAsync(table, id, current);
            previous = id;
        }

        while ((table.AllocateRequestId() >> 1) < table.Capacity - 1) { }
        var wrapped = table.Rent<int>(out var wrappedId);
        Ensure((wrappedId >> 1) == table.Capacity + 2 && table.Contains(firstId) && table.Contains(secondId),
            "a probe crossing the wrap must skip both the inline and paged collisions");
        Ensure(ReferenceEquals(pinned, PendingRequestTableTestFixture.CapturePage(table, 0)),
            "a page containing a live call cannot be recycled");
        await FinishResponseAsync(table, wrappedId, wrapped);
        await FinishResponseAsync(table, firstId, first);
        await FinishResponseAsync(table, secondId, second);
        Ensure(table.ActiveCount == 0 && table.Count == 0 && table.AttachedSlotCount == 256 &&
            ReferenceEquals(pinned, PendingRequestTableTestFixture.CaptureSpare(table)),
            "idle storage must shrink to one warm page and one spare");
        table.Dispose();
        Ensure(table.AttachedSlotCount == 0 && PendingRequestTableTestFixture.CaptureSpare(table) is null,
            "disposal must drop both cached pages");
    }

    [Test]
    public async Task WarmReturnsAcrossWrapShouldKeepTheLastCallPinnedUntilItCompletes()
    {
        using var table = PendingRequestTableTestFixture.Create(512);
        var inline = table.Rent<int>(out var inlineId);
        var held = table.Rent<int>(out var heldId);
        await FinishResponseAsync(table, inlineId, inline);
        var original = PendingRequestTableTestFixture.CapturePage(table, 0);

        // Keep page 0 warm for more completions than it has cells. One-way
        // traffic skips page 1 on the first lap, and the held ID collides on
        // the second. Both deferred and direct returns must release capacity.
        for (var lap = 0; lap < 2; lap++)
        {
            for (var index = 0; index < 192; index++)
            {
                var operation = table.Rent<int>(out var id);
                await FinishResponseAsync(table, id, operation);
            }
            Ensure(table.ActiveCount == 1 && table.Count == 1 && table.Contains(heldId) &&
                table.AttachedSlotCount == 256, "only the held call should remain on the warm page");
            var expected = lap == 0 ? 193 : 256;
            Ensure(PendingRequestTableTestFixture.CapturePageCounts(table, 0) == (expected, expected + 1),
                "the warm pin and at most 255 returns must be deferred separately from the live call");
            var lastSkippedIndex = lap == 0 ? 511 : 767;
            while ((table.AllocateRequestId() >> 1) < lastSkippedIndex) { }
        }

        var next = table.Rent<int>(out var nextId);
        Ensure(PendingRequestTableTestFixture.CapturePageCounts(table, 0) == (0, 1),
            "changing pages must settle the deferred returns exactly once");
        Ensure(original is not null && (nextId >> 1) == 768 && table.AttachedSlotCount == 512 && table.Contains(heldId) &&
            ReferenceEquals(original, PendingRequestTableTestFixture.CapturePage(table, 0)),
            "closing a full return batch must leave the outstanding pin intact");
        await FinishResponseAsync(table, heldId, held);
        Ensure(table.AttachedSlotCount == 256 &&
            ReferenceEquals(original, PendingRequestTableTestFixture.CaptureSpare(table)),
            "the final cold completion must retire the original page");

        while ((table.AllocateRequestId() >> 1) < 1024) { }
        var rebound = table.Rent<int>(out var reboundId);
        Ensure((reboundId >> 1) == 1025 && heldId == 3 && table.Contains(nextId) &&
            ReferenceEquals(original, PendingRequestTableTestFixture.CapturePage(table, 0)) &&
            !table.TryComplete(heldId, PendingCallCompletionReason.ConnectionClosed),
            "a late completion must not claim the rebound page at the same offset");
        await FinishResponseAsync(table, nextId, next);
        await FinishResponseAsync(table, reboundId, rebound);
        table.Dispose();
        Ensure(table.ActiveCount == 0 && table.Count == 0 && table.AttachedSlotCount == 0,
            "disposal must also settle the new warm batch");
    }

    [Test]
    public async Task RepeatedFourWindowBurstsShouldReusePagesThenShrinkUnderLowDemand()
    {
        using var table = PendingRequestTableTestFixture.Create();
        var ids = new long[1024];
        var operations = new RpcRequestOperation<int>[ids.Length];
        var firstBurst = new HashSet<Array>();
        for (var round = 0; round < 4; round++)
        {
            var firstPage = 1 + 8 * round;
            while ((table.AllocateRequestId() >> 1) < firstPage * 256 - 1) { }
            for (var index = 0; index < ids.Length; index++)
                operations[index] = table.Rent<int>(out ids[index]);

            // Hold one replacement in each of four new windows while keeping
            // the original four pages live, at a constant peak of 1,024 calls.
            for (var window = 0; window < 4; window++)
            {
                var index = (window + 1) * 256 - 1;
                await FinishResponseAsync(table, ids[index], operations[index]);
                if (window > 0)
                    for (var skip = 0; skip < 255; skip++)
                        table.AllocateRequestId();
                operations[index] = table.Rent<int>(out ids[index]);
            }
            Ensure(table.ActiveCount == 1024 && table.Count == 1024 && table.AttachedSlotCount == 2048,
                "the same peak must cover eight distinct pages");
            var seen = new HashSet<Array>();
            for (var page = firstPage; page < firstPage + 8; page++)
            {
                var cells = PendingRequestTableTestFixture.CapturePage(table, page);
                Ensure(cells is not null && seen.Add(cells) && (round == 0 ? firstBurst.Add(cells) : firstBurst.Contains(cells)),
                    "a repeated burst allocated a new page or aliased an active one");
            }
            for (var index = 0; index < ids.Length; index++)
                await FinishResponseAsync(table, ids[index], operations[index]);
            Ensure(table.ActiveCount == 0 && table.AttachedSlotCount == 256 &&
                PendingRequestTableTestFixture.CaptureBurstCache(table)?.Length == 6,
                "the burst reserve must stay bounded and out of deadline scans");
        }

        for (var page = 0; page < 16; page++)
        {
            for (var skip = 0; skip < 255; skip++)
                table.AllocateRequestId();
            var operation = table.Rent<int>(out var id);
            await FinishResponseAsync(table, id, operation);
        }
        Ensure(table.AttachedSlotCount == 256 && PendingRequestTableTestFixture.CaptureBurstCache(table) is null,
            "sixteen low-demand page openings must release the extra cache");
    }

    [Test]
    public async Task QuietSamplesShouldDropOnlyDetachedPagesAndRestartAfterActivity()
    {
        using var table = PendingRequestTableTestFixture.Create();
        table.TrimIdlePageReserve();
        Ensure(!table.SlotsMaterialized, "sampling allocated a directory");
        // Fill the warm page, spare and all six burst slots. Leave the next
        // registrations on the same warm page so they cannot rotate the spare.
        var ids = new long[7 * 256 + 1];
        var operations = new RpcRequestOperation<int>[ids.Length];
        for (var i = 0; i < ids.Length; i++)
            operations[i] = table.Rent<int>(out ids[i]);
        for (var i = 0; i < ids.Length; i++)
            await FinishResponseAsync(table, ids[i], operations[i]);
        var spare = PendingRequestTableTestFixture.CaptureSpare(table);
        var burst = PendingRequestTableTestFixture.CaptureBurstCache(table);
        Ensure(spare is not null && burst is { Length: 6 } && burst.Cast<object?>().All(page => page is not null),
            "missing burst reserve");
        var busy = table.Rent<int>(out var busyId);
        table.TrimIdlePageReserve();
        Ensure(table.Contains(busyId), "sample counted a busy table as idle");
        await FinishResponseAsync(table, busyId, busy);
        table.TrimIdlePageReserve();
        Ensure(ReferenceEquals(spare, PendingRequestTableTestFixture.CaptureSpare(table)), "first idle sample trimmed a spare");
        var operation = table.Rent<int>(out var id);
        await FinishResponseAsync(table, id, operation);
        table.TrimIdlePageReserve();
        Ensure(ReferenceEquals(spare, PendingRequestTableTestFixture.CaptureSpare(table)) &&
            ReferenceEquals(burst, PendingRequestTableTestFixture.CaptureBurstCache(table)),
            "intervening calls must restart the idle interval");
        var warm = PendingRequestTableTestFixture.CapturePage(table, (int)((id >> 1) / 256));
        await CheckTrimSkipsBusyGateAsync(table);
        // Plain OneWay takes a wire ID each heartbeat but never enters the table.
        table.AllocateRequestId();
        table.TrimIdlePageReserve();
        Ensure(PendingRequestTableTestFixture.CaptureSpare(table) is null &&
            PendingRequestTableTestFixture.CaptureBurstCache(table) is null, "quiet reserve was retained");
        Ensure(warm is not null && ReferenceEquals(warm, PendingRequestTableTestFixture.CapturePage(table, (int)((id >> 1) / 256))),
            "trim replaced the warm page");
        table.AllocateRequestId();
        table.TrimIdlePageReserve();
        Ensure(table.AttachedSlotCount == 256, "one sample retired the warm page");
        table.AllocateRequestId();
        table.TrimIdlePageReserve();
        Ensure(table.AttachedSlotCount == 0 &&
            PendingRequestTableTestFixture.CaptureSpare(table) is null, "one-way traffic retained the final page");
        var next = table.Rent<int>(out var nextId);
        for (var i = 0; i < 256; i++)
            table.AllocateRequestId();
        var across = table.Rent<int>(out var acrossId);
        await FinishResponseAsync(table, acrossId, across);
        await FinishResponseAsync(table, nextId, next);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QuietSinglePageCanReopenAtFullCapacityAndHonorGoAway(bool listener)
    {
        var role = listener ? PeerTransportRole.Listener : PeerTransportRole.Dialer;
        var clock = new ManualTimeProvider();
        using var table = new PendingRequestTable(8, PendingRequestTableTestFixture.Codecs,
            PendingRequestTableTestFixture.Owner, clock, role);
        // The deadline scheduler already owns a disarmed timer at construction.
        var baselineTimers = clock.CreatedTimerCount;
        var first = table.Rent<int>(out var firstId);
        var second = table.Rent<int>(out var secondId);
        await FinishResponseAsync(table, firstId, first);
        await FinishResponseAsync(table, secondId, second);
        table.TrimIdlePageReserve();
        Ensure(table.AttachedSlotCount == 8, "first idle sample retired a warm page");
        Ensure(table.AllocateRequestId() == secondId + 2, "one-way must advance the shared wire sequence");
        table.TrimIdlePageReserve();
        Ensure(table.AttachedSlotCount == 0 &&
            PendingRequestTableTestFixture.CaptureSpare(table) is null &&
            PendingRequestTableTestFixture.CapturePageCounts(table, 0) == (0, int.MinValue),
            "the final empty page remained after trim");
        Ensure(clock.CreatedTimerCount == baselineTimers && clock.EarliestTimerTimestamp == long.MaxValue,
            "idle sampling created or armed a timer");

        var ids = new long[table.Capacity];
        var operations = new RpcRequestOperation<int>[ids.Length];
        for (var i = 0; i < ids.Length; i++)
            operations[i] = table.Rent<int>(out ids[i]);
        table.TrimIdlePageReserve();
        Ensure(table.Count == ids.Length && table.ActiveCount == ids.Length &&
            !table.TryComplete(secondId, PendingCallCompletionReason.UserCancellation) &&
            table.Contains(ids[^1]), "a stale ID or sample affected a reused cell");

        var draining = new SharpLinkException(SharpLinkErrorCode.Unavailable, "draining");
        table.ApplyGoAway((ulong)ids[3], draining);
        for (var i = 4; i < ids.Length; i++)
            Ensure(ReferenceEquals(await CaptureExceptionAsync(operations[i].AsValueTask().AsTask()), draining),
                "GoAway did not reject a reopened call above its bound");
        for (var i = 0; i < 4; i++)
            await FinishResponseAsync(table, ids[i], operations[i]);
        table.TrimIdlePageReserve();
        table.TrimIdlePageReserve();
        var late = table.Rent<int>(out _);
        Ensure(ReferenceEquals(await CaptureExceptionAsync(late.AsValueTask().AsTask()), draining) &&
            table.Count == 0 && table.ActiveCount == 0, "trim lost the negotiated GoAway bound");
    }

    private static async Task CheckTrimSkipsBusyGateAsync(PendingRequestTable table)
    {
        var gate = typeof(PendingRequestTable).GetField("_slotsInitializationGate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(table)!;
        using var release = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = Task.Run(() =>
        {
            lock (gate)
            {
                held.SetResult();
                Ensure(release.Wait(TimeSpan.FromSeconds(10)), "heartbeat waited for the page gate");
            }
        });
        try
        {
            await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
            table.TrimIdlePageReserve();
            Ensure(PendingRequestTableTestFixture.CaptureSpare(table) is not null,
                "busy gate must defer the trim for another heartbeat");
        }
        finally
        {
            release.Set();
            await owner;
        }
    }

    [Test]
    public async Task DeadlineAndShutdownShouldReachNonAdjacentPages()
    {
        var clock = new ManualTimeProvider();
        using var table = PendingRequestTableTestFixture.Create(1_048_576, timeProvider: clock);
        var first = table.Rent<int>(out var firstId);
        var delay = TimeSpan.FromMilliseconds(10);
        var expiring = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(delay, clock), default, out var expiringId);
        await FinishResponseAsync(table, firstId, first);
        for (var index = 0; index < 4096; index++)
            table.AllocateRequestId();
        var live = table.Rent<int>(out var liveId);
        Ensure(table.DeadlineSlotSpan == 512 && table.Contains(expiringId) && table.Contains(liveId),
            "the hard maximum must not cause a capacity-wide cell scan");
        clock.Advance(delay);
        var expiration = await CaptureExceptionAsync(expiring.AsValueTask().AsTask());
        Ensure(expiration is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
            "the earlier page must still expire");
        Ensure(table.Contains(liveId) && table.Count == 1 && table.AttachedSlotCount == 256,
            "the scan must release the expired page and keep the other page discoverable");
        table.Dispose();
        var shutdown = await CaptureExceptionAsync(live.AsValueTask().AsTask());
        Ensure(shutdown is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed },
            "shutdown must claim the remaining page");
        Ensure(table.ActiveCount == 0 && table.Count == 0 && table.AttachedSlotCount == 0,
            "shutdown must leave no reservations or pages");
    }

    [Test]
    public async Task ReentrantDisconnectScanShouldNotFollowAnArrayIntoAnotherPage()
    {
        using var table = PendingRequestTableTestFixture.Create(512);
        var inline = table.Rent<int>(out var inlineId);
        for (var skip = 0; skip < 256; skip++)
            table.AllocateRequestId();
        var stream = table.Rent(Int32Codec.Instance, PendingCallKind.ClientStreaming,
            default, default, out var streamId);
        await FinishResponseAsync(table, inlineId, inline);

        // Draining page 1, offset 1, cancels the producer synchronously. Register
        // at offset 2 in the already visited page 0. Without a scan pin the old
        // array could move there and the same sweep would claim the new request.
        RpcRequestOperation<int>? replacement = null;
        long replacementId = 0;
        using var registration = table.GetProducerCancellationToken(streamId).Register(() =>
        {
            for (var skip = 0; skip < 256; skip++)
                table.AllocateRequestId();
            replacement = table.Rent<int>(out replacementId);
        });
        var failure = new IOException("disconnect");
        table.FailAllPendingRequests(failure);
        Ensure(ReferenceEquals(failure, await CaptureExceptionAsync(stream.AsValueTask().AsTask())),
            "the first terminal must still reach the old operation");
        Ensure((streamId >> 1) == 257 && (replacementId >> 1) == 514 && table.Contains(replacementId) && table.Count == 1,
            "a scan must keep its original page binding throughout reentrant completion");
        await FinishResponseAsync(table, replacementId, replacement!);
        Ensure(table.ActiveCount == 0 && table.AttachedSlotCount == 256, "the scan must release its page");
    }

    [Test]
    public async Task ConcurrentBoundaryCrossingsShouldNotLosePublications()
    {
        using var table = PendingRequestTableTestFixture.Create(1024);
        var first = table.Rent<int>(out var firstId);
        var second = table.Rent<int>(out var secondId);
        await FinishResponseAsync(table, firstId, first);
        await FinishResponseAsync(table, secondId, second);

        await Parallel.ForAsync(0, 8, CancellationToken.None, async (_, _) =>
        {
            for (var index = 0; index < 1024; index++)
            {
                var operation = table.Rent<int>(out var id);
                Ensure(table.Contains(id), "an installed call must stay reachable during page rotation");
                await FinishResponseAsync(table, id, operation);
            }
        });
        Ensure(table.Count == 0 && table.ActiveCount == 0 && table.AttachedSlotCount == 256,
            "concurrent pin and release must leave only the warm page attached");
        table.Dispose();
        Ensure(table.AttachedSlotCount == 0, "no outstanding pins may outlive the final warm page");
    }

    private static async Task CompleteForCleanup(PendingRequestTable table, long id, RpcRequestOperation<int> operation)
    {
        var cleanup = new IOException("pending storage test cleanup");
        Ensure(table.TryComplete(id, PendingCallCompletionReason.ConnectionClosed, cleanup),
            "cleanup should win the pending slot exactly once");
        var failure = await CaptureExceptionAsync(operation.AsValueTask().AsTask());
        Ensure(ReferenceEquals(failure, cleanup), "cleanup exception should flow through the operation");
    }

    private static async Task FinishResponseAsync(PendingRequestTable table, long id, RpcRequestOperation<int> operation)
    {
        var payload = SValue;
        Ensure(table.Dispatch(id, ref payload), "response must rediscover the original cell");
        Ensure(await operation.AsValueTask() == 42, "response value must reach the owning operation");
    }

    private static async Task<Exception?> CaptureExceptionAsync(Task task)
    {
        try { await task; return null; }
        catch (Exception exception) { return exception; }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
