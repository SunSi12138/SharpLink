using System.Threading;
using System.Threading.Tasks.Sources;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public sealed class RpcRequestOperationWorkItemTests
{
    [Test]
    public async Task UnsafeContinuationDispatchesAsynchronouslyAndRejectsStaleTokensWithoutCorruptingLiveOperation()
    {
        var returned = 0;
        var op = new RpcRequestOperation<int>(_ => Interlocked.Increment(ref returned));
        var task = op.AsValueTask();
        var staleToken = unchecked((short)(op.GetStatus(0) == ValueTaskSourceStatus.Pending ? 1 : 0));

        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var awaiter = task.ConfigureAwait(false).GetAwaiter();
        awaiter.UnsafeOnCompleted(() => tcs.TrySetResult(awaiter.GetResult()));

        // A stale token must fail without overwriting the active operation's continuation.
        var threwStale = false;
        try
        {
            ((IValueTaskSource<int>)op).OnCompleted(
                static _ => throw new InvalidOperationException("Stale continuation must never run."),
                null,
                staleToken,
                ValueTaskSourceOnCompletedFlags.None);
        }
        catch (InvalidOperationException)
        {
            threwStale = true;
        }

        if (!threwStale)
            throw new InvalidOperationException("Expected stale token OnCompleted to throw InvalidOperationException.");

        var completionThreadId = 0;
        var inCompleteResponse = 0;
        var continuationThreadId = 0;
        var continuationWasThreadPool = false;
        var continuationSawInCompleteResponse = 0;

        // Replace tcs hook via a dedicated non-ThreadPool completion thread to prove async dispatch.
        var op2 = new RpcRequestOperation<int>(_ => Interlocked.Increment(ref returned));
        var task2 = op2.AsValueTask();
        var tcs2 = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var awaiter2 = task2.ConfigureAwait(false).GetAwaiter();
        awaiter2.UnsafeOnCompleted(() =>
        {
            Volatile.Write(ref continuationThreadId, Environment.CurrentManagedThreadId);
            continuationWasThreadPool = Thread.CurrentThread.IsThreadPoolThread;
            Volatile.Write(ref continuationSawInCompleteResponse, Volatile.Read(ref inCompleteResponse));
            tcs2.TrySetResult(awaiter2.GetResult());
        });

        var completer = new Thread(() =>
        {
            Volatile.Write(ref completionThreadId, Environment.CurrentManagedThreadId);
            Volatile.Write(ref inCompleteResponse, 1);
            try
            {
                op.CompleteResponse(null);
                op2.CompleteResponse(null);
            }
            finally
            {
                Volatile.Write(ref inCompleteResponse, 0);
            }
        })
        {
            IsBackground = true
        };
        completer.Start();
        completer.Join(TimeSpan.FromSeconds(5));

        var result = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        var result2 = await tcs2.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (result != 0 || result2 != 0 || Volatile.Read(ref returned) != 2)
            throw new InvalidOperationException($"Unexpected completion state: result={result}, result2={result2}, returned={returned}.");
        if (Volatile.Read(ref continuationThreadId) == Volatile.Read(ref completionThreadId) ||
            !continuationWasThreadPool)
        {
            throw new InvalidOperationException(
                $"Unsafe continuation did not dispatch asynchronously off completion thread: " +
                $"completionTid={Volatile.Read(ref completionThreadId)}, contTid={Volatile.Read(ref continuationThreadId)}, " +
                $"isTp={continuationWasThreadPool}, sawInComplete={Volatile.Read(ref continuationSawInCompleteResponse)}.");
        }
    }

    [Test]
    public async Task AlreadyCompletedUnsafeContinuationDispatchesOnceOffCallerThread()
    {
        var returned = 0;
        var op = new RpcRequestOperation<int>(_ => Interlocked.Increment(ref returned));
        var task = op.AsValueTask();
        op.CompleteResponse(null);

        var callerThreadId = 0;
        var continuationThreadId = 0;
        var continuationWasThreadPool = false;
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var caller = new Thread(() =>
        {
            Volatile.Write(ref callerThreadId, Environment.CurrentManagedThreadId);
            var awaiter = task.ConfigureAwait(false).GetAwaiter();
            awaiter.UnsafeOnCompleted(() =>
            {
                Volatile.Write(ref continuationThreadId, Environment.CurrentManagedThreadId);
                continuationWasThreadPool = Thread.CurrentThread.IsThreadPoolThread;
                done.TrySetResult(awaiter.GetResult());
            });
        })
        {
            IsBackground = true
        };
        caller.Start();
        caller.Join(TimeSpan.FromSeconds(5));

        var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (result != 0 || Volatile.Read(ref returned) != 1)
            throw new InvalidOperationException($"Unexpected already-completed state: result={result}, returned={returned}.");
        if (Volatile.Read(ref continuationThreadId) == Volatile.Read(ref callerThreadId) ||
            !continuationWasThreadPool)
        {
            throw new InvalidOperationException(
                $"Already-completed unsafe continuation ran inline instead of on ThreadPool: " +
                $"callerTid={Volatile.Read(ref callerThreadId)}, contTid={Volatile.Read(ref continuationThreadId)}, isTp={continuationWasThreadPool}.");
        }
    }

    [Test]
    public async Task ContextFlowingContinuationPreservesExecutionContextAcrossCompletion()
    {
        var returned = 0;
        var op = new RpcRequestOperation<int>(_ => Interlocked.Increment(ref returned));
        var task = op.AsValueTask();

        var ambient = new AsyncLocal<int> { Value = 42 };
        var observed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var awaiter = task.ConfigureAwait(false).GetAwaiter();
        awaiter.OnCompleted(() =>
        {
            _ = awaiter.GetResult();
            observed.TrySetResult(ambient.Value);
        });

        ambient.Value = 0;
        op.CompleteResponse(null);
        var flowed = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (flowed != 42 || Volatile.Read(ref returned) != 1)
            throw new InvalidOperationException($"ExecutionContext did not flow: observed={flowed}, returned={returned}.");
    }
}
