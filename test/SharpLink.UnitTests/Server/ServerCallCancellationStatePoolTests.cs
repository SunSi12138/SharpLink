using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed class ServerCallCancellationStatePoolTests
{
    [Test]
    [NotInParallel]
    public void FullPoolDiscardsExcessAndAllocatesWhenEmpty()
    {
        // Holding the entire retained capacity plus some calls empties the pool
        // regardless of what earlier tests left in it.
        const int retained = 4096;
        const int excess = 17;
        var first = new ServerCallCancellationState[retained + excess];
        for (var i = 0; i < first.Length; i++)
            first[i] = Rent(i + 1);

        try
        {
            Require(first.ToHashSet().Count == first.Length, "A state was rented twice while still owned.");
        }
        finally
        {
            foreach (var state in first)
                state.Dispose();
        }

        var retainedStates = first.Take(retained).ToHashSet();
        var allReturned = first.ToHashSet();
        var second = new List<ServerCallCancellationState>(retained + 1);
        try
        {
            for (var i = 0; i < retained; i++)
            {
                var state = Rent(i + 1);
                second.Add(state);
                Require(retainedStates.Remove(state), "The bounded pool reused an excess or live state.");
            }

            var miss = Rent(retained + 1);
            second.Add(miss);
            Require(!allReturned.Contains(miss), "An empty pool did not fall back to a new state.");
        }
        finally
        {
            foreach (var state in second)
                state.Dispose();
        }
    }

    [Test]
    public void ConcurrentRentAndReturnKeepLiveStatesDistinct()
    {
        var active = new ConcurrentDictionary<ServerCallCancellationState, long>();
        Parallel.For(0, 8, worker =>
        {
            for (var i = 0; i < 4096; i++)
            {
                var requestId = 1L + worker * 4096L + i;
                using var state = Rent(requestId);
                Require(active.TryAdd(state, requestId), "A live state was rented to a second caller.");
                try
                {
                    Thread.SpinWait(24);
                    Require(state.RequestId == requestId, "The live state's request ID changed.");
                }
                finally
                {
                    Require(active.TryRemove(state, out var owner) && owner == requestId, "The active owner changed.");
                }
            }
        });
        Require(active.IsEmpty, "The parallel test left an active owner.");
    }

    [Test]
    [NotInParallel]
    public void EmptyHomeStripeReusesAStateFromAnotherStripe()
    {
        var held = new ServerCallCancellationState[4096];
        for (var i = 0; i < held.Length; i++)
            held[i] = Rent(i + 1);

        try
        {
            var shardCount = (int)typeof(ServerCallCancellationState)
                .GetField("ShardCount", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetRawConstantValue()!;
            var home = Environment.CurrentManagedThreadId & (shardCount - 1);
            var seed = Rent(5000);
            seed.Dispose(); // All previously retained states remain held; only this state is idle.
            ServerCallCancellationState? crossStripe = null;
            Exception? failure = null;
            Thread? worker = null;
            for (var attempt = 0; attempt < shardCount; attempt++)
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        using var state = Rent(5001);
                        Require(state.RequestId == 5001, "Unexpected request identity after a steal.");
                        crossStripe = state;
                    }
                    catch (Exception error)
                    {
                        failure = error;
                    }
                })
                {
                    IsBackground = true
                };
                if ((thread.ManagedThreadId & (shardCount - 1)) == home)
                    continue;
                worker = thread;
                break;
            }

            Require(worker is not null, "Couldn't create a worker in a different stripe.");
            worker!.Start();
            Require(worker.Join(5000), "Cross-stripe rent did not finish.");
            if (failure is not null)
                throw new InvalidOperationException("Cross-stripe worker failed.", failure);
            Require(ReferenceEquals(seed, crossStripe), "An idle donor was skipped in an otherwise empty pool.");

            using var returned = Rent(5002); // The worker returned its lease to the other stripe.
            Require(ReferenceEquals(seed, returned) && returned.RequestId == 5002,
                "The main thread did not recover the cross-stripe return.");
        }
        finally
        {
            foreach (var state in held)
                state.Dispose();
        }
    }

    private static ServerCallCancellationState Rent(long id) =>
        ServerCallCancellationState.Rent(id, default, TimeProvider.System,
            CancellationToken.None, CancellationToken.None, supportsCooperativeCancellation: false);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
