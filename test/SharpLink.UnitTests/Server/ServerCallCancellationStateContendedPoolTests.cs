using System.Linq;
using System.Threading;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed class ServerCallCancellationStateContendedPoolTests
{
    private static readonly TimeSpan RaceCoordinationTimeout = TimeSpan.FromSeconds(10);

    [Test]
    public void ContendedNonemptyDonorIsRetriedBeforeAllocating()
        => AssertContendedDonorRetry(emptyFirstDonor: false);

    [Test]
    public void ContendedDonorEmptiedDuringRetryDoesNotPreventBorrowingAnotherDonor()
        => AssertContendedDonorRetry(emptyFirstDonor: true);

    [Test]
    public void AvailableDonorStillWinsBeforeWaitingOnBusyDonor()
    {
        using var busy = Rent(1);
        using var available = Rent(2);
        var shards = CreateIsolatedPoolShards();
        Task<ServerCallCancellationState?>? worker = null;
        try
        {
            lock (shards[1].Gate)
            {
                shards[1].PushUnderGate(busy);
                lock (shards[2].Gate)
                    shards[2].PushUnderGate(available);

                worker = LongRunningTestWorker.Run(() => ServerCallCancellationState.TakeRetained(
                    shards, 0, static () => throw new InvalidOperationException("unexpected contended retry")));
                Ensure(worker.Wait(RaceCoordinationTimeout),
                    "an available donor must not wait for an earlier busy donor");
                Ensure(ReferenceEquals(worker.GetAwaiter().GetResult(), available),
                    "the fast scan must borrow the available state");
                Ensure(shards[1].Count == 1, "the busy donor must retain its state");
            }
        }
        finally
        {
            if (worker is not null)
                LongRunningTestWorker.Join(worker, RaceCoordinationTimeout);
        }
    }

    private static void AssertContendedDonorRetry(bool emptyFirstDonor)
    {
        using var first = Rent(1);
        using var second = Rent(2);
        var shards = CreateIsolatedPoolShards();
        using var retryEntered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        Task<ServerCallCancellationState?>? worker = null;
        try
        {
            // These gates belong to an isolated test pool. Production never nests
            // shard gates; the test holds two only to force both TryEnter failures.
            lock (shards[1].Gate)
            {
                lock (shards[2].Gate)
                {
                    shards[1].PushUnderGate(first);
                    if (emptyFirstDonor)
                        shards[2].PushUnderGate(second);

                    worker = LongRunningTestWorker.Run(() => ServerCallCancellationState.TakeRetained(
                        shards, 0, () =>
                        {
                            retryEntered.Set();
                            if (!proceed.Wait(RaceCoordinationTimeout))
                                throw new TimeoutException("contended retry test was not released");
                        }));
                    Ensure(retryEntered.Wait(RaceCoordinationTimeout),
                        "the failed fast scan must reach the contended-donor retry");
                    if (emptyFirstDonor)
                        Ensure(ReferenceEquals(shards[1].PopUnderGate(), first),
                            "another renter consumed the first donor before the retry");
                    proceed.Set();
                }
            }

            Ensure(worker.Wait(RaceCoordinationTimeout), "contended retry must finish");
            Ensure(ReferenceEquals(worker.GetAwaiter().GetResult(), emptyFirstDonor ? second : first),
                "retry must borrow the retained state rather than return a miss");
            Ensure(ServerCallCancellationState.TakeRetained(shards, 0) is null,
                "a truly empty pool must still report a miss");
        }
        finally
        {
            proceed.Set();
            if (worker is not null)
                LongRunningTestWorker.Join(worker, RaceCoordinationTimeout);
        }
    }

    private static ServerCallCancellationState.RetainedShard[] CreateIsolatedPoolShards()
        => Enumerable.Range(0, 8).Select(static _ => new ServerCallCancellationState.RetainedShard()).ToArray();

    private static ServerCallCancellationState Rent(long id) =>
        ServerCallCancellationState.Rent(id, default, TimeProvider.System,
            CancellationToken.None, CancellationToken.None, supportsCooperativeCancellation: false);

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
