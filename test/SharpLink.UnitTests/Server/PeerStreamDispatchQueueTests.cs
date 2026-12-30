using System.Linq;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed class PeerStreamDispatchQueueTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ScheduleFailurePreservesWaitingCallsAndTheirCallbacks(bool throws)
    {
        var callbacks = new Queue<IThreadPoolWorkItem>();
        var failure = new IOException("Injected scheduling failure.");
        var reject = false;
        var queue = new PeerStreamDispatchQueue(callback =>
        {
            if (reject)
                return throws ? throw failure : false;
            callbacks.Enqueue(callback);
            return true;
        });
        var seen = new List<int>();
        queue.Enqueue(new Call(_ => seen.Add(1)));
        queue.Enqueue(new Call(_ => seen.Add(2)));
        var rejected = new Call(_ => seen.Add(3));
        reject = true;
        Exception? observed = null;
        try { queue.Enqueue(rejected); }
        catch (Exception error) { observed = error; }
        reject = false;

        Require(throws ? ReferenceEquals(observed, failure) : observed is InvalidOperationException);
        Require(callbacks.Count == 2 && seen.Count == 0);
        queue.Enqueue(new Call(_ => seen.Add(4)));
        Require(callbacks.Count == 3);
        Drain(callbacks);
        Require(seen is [1, 2, 4]);

        queue.Enqueue(rejected);
        Require(callbacks.Count == 1);
        Drain(callbacks);
        Require(seen is [1, 2, 4, 3]);
    }

    [Test]
    public void SpareCallbackCanServeALaterArrivalOrRetireEmpty()
    {
        var queue = CreateQueue(out var callbacks);
        var seen = new List<int>();
        queue.Enqueue(new Call(_ => seen.Add(1)));
        queue.Enqueue(new Call(_ => seen.Add(2)));
        callbacks.Dequeue().Execute();
        Require(seen is [1, 2] && callbacks.Count == 1);

        queue.Enqueue(new Call(_ => seen.Add(3)));
        Require(callbacks.Count == 1);
        callbacks.Dequeue().Execute();
        Require(seen is [1, 2, 3]);

        queue.Enqueue(new Call(_ => seen.Add(4)));
        queue.Enqueue(new Call(_ => seen.Add(5)));
        callbacks.Dequeue().Execute();
        Require(seen is [1, 2, 3, 4, 5] && callbacks.Count == 1);
        callbacks.Dequeue().Execute();
        Require(seen is [1, 2, 3, 4, 5] && callbacks.Count == 0);

        queue.Enqueue(new Call(_ => seen.Add(6)));
        Require(callbacks.Count == 1);
        Drain(callbacks);
        Require(seen is [1, 2, 3, 4, 5, 6]);
    }

    [Test]
    public void RetiringASurplusCallbackKeepsOnePostedCallbackPerWaitingCall()
    {
        var queue = CreateQueue(out var callbacks);
        var seen = new List<int>();
        queue.Enqueue(new Call(_ => seen.Add(1)));
        queue.Enqueue(new Call(_ =>
        {
            seen.Add(2);
            // Hold the cooperation hint open regardless of timer resolution or
            // scheduling delays. The queue still owns two tickets for one call.
            typeof(PeerStreamDispatchQueue).GetField("_turnStarted",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(queue, long.MaxValue);
            callbacks.Dequeue().Execute();
            Require(seen is [1, 2] && callbacks.Count == 1);

            // With just enough callbacks, the next enqueue needs a new ticket
            // and a sibling must be able to run before this handler returns.
            queue.Enqueue(new Call(_ => seen.Add(4)));
            Require(callbacks.Count == 2);
            callbacks.Dequeue().Execute();
            Require(seen is [1, 2, 3, 4]);
        }));
        queue.Enqueue(new Call(_ => seen.Add(3)));
        callbacks.Dequeue().Execute();
        Drain(callbacks);
        Require(seen is [1, 2, 3, 4]);

        queue.Enqueue(new Call(_ => seen.Add(5)));
        Require(callbacks.Count == 1);
        Drain(callbacks);
        Require(seen is [1, 2, 3, 4, 5]);
    }

    [Test]
    public void OneCallbackLeavesRoomForOtherConnectionsDuringASustainedBurst()
    {
        var queue = CreateQueue(out var callbacks);
        var seen = new List<int>();
        for (var i = 0; i < 24; i++)
            Publish(i);
        Require(callbacks.Count == 24);

        callbacks.Dequeue().Execute();
        Require(seen.Count is > 1 and <= 8);
        var spare = seen.Count - 1;
        for (var i = 0; i < spare; i++)
            Publish(24 + i);
        Require(callbacks.Count == 23);
        Publish(24 + spare);
        Require(callbacks.Count == 24);

        Drain(callbacks);
        Require(seen.SequenceEqual(Enumerable.Range(0, 25 + spare)));

        void Publish(int id) => queue.Enqueue(new Call(_ => seen.Add(id)));
    }

    [Test]
    public void ReusingAnExecutingNodePreservesBothItsOldAndNewSuccessors()
    {
        var queue = CreateQueue(out var callbacks);
        var seen = new List<int>();
        var uses = 0;
        queue.Enqueue(new Call(self =>
        {
            Require(self.Next is null);
            if (++uses == 1)
            {
                seen.Add(1);
                // Simulate a pool return and immediate reuse before Execute
                // unwinds. The first invocation must leave the new link alone.
                queue.Enqueue(self);
                queue.Enqueue(new Call(_ => seen.Add(4)));
            }
            else
                seen.Add(3);
        }));
        queue.Enqueue(new Call(_ => seen.Add(2)));
        Drain(callbacks);
        Require(uses == 2 && seen is [1, 2, 3, 4]);
    }

    [Test]
    public void ThrowingCallLeavesIndependentCallbacksForWaitingAndFutureCalls()
    {
        var queue = CreateQueue(out var callbacks);
        var seen = new List<int>();
        var failure = new IOException("Injected execution failure.");
        queue.Enqueue(new Call(_ => seen.Add(1)));
        queue.Enqueue(new Call(_ =>
        {
            seen.Add(2);
            throw failure;
        }));
        queue.Enqueue(new Call(_ => seen.Add(3)));

        Exception? observed = null;
        try { callbacks.Dequeue().Execute(); }
        catch (Exception error) { observed = error; }
        Require(ReferenceEquals(observed, failure) && seen is [1, 2]);
        queue.Enqueue(new Call(_ => seen.Add(4)));
        Require(callbacks.Count == 2);
        Drain(callbacks);
        Require(seen is [1, 2, 3, 4]);
    }

    [Test]
    public async Task PostedSiblingStartsWhileFirstCallIsBlocked()
    {
        var queue = CreateQueue(out var callbacks);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var executions = 0;
        queue.Enqueue(new Call(_ =>
        {
            entered.SetResult();
            release.Wait();
        }));
        queue.Enqueue(new Call(_ => Interlocked.Increment(ref executions)));
        Require(callbacks.Count == 2);
        var first = callbacks.Dequeue();
        var sibling = callbacks.Dequeue();
        var running = Start(first);
        Task? other = null;
        try
        {
            await entered.Task.WaitAsync(Limit);
            other = Start(sibling);
            await other.WaitAsync(Limit);
            Require(!running.IsCompleted && Volatile.Read(ref executions) == 1);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(running, other ?? Task.CompletedTask).WaitAsync(Limit);
        }
        Require(executions == 1 && callbacks.Count == 0);

        static Task Start(IThreadPoolWorkItem callback) => Task.Factory.StartNew(
            callback.Execute, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static PeerStreamDispatchQueue CreateQueue(out Queue<IThreadPoolWorkItem> callbacks)
    {
        var posted = callbacks = new Queue<IThreadPoolWorkItem>();
        return new PeerStreamDispatchQueue(callback =>
        {
            posted.Enqueue(callback);
            return true;
        });
    }

    private static void Drain(Queue<IThreadPoolWorkItem> callbacks)
    {
        while (callbacks.TryDequeue(out var callback))
            callback.Execute();
    }

    private sealed class Call(Action<Call> execute) : PeerStreamDispatchQueue.WorkItem
    {
        public override void Execute() => execute(this);
    }

    private static void Require(bool condition,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException(expression);
    }
}
