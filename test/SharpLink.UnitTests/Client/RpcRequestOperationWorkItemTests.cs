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

        op.CompleteResponse(null);
        var result = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (result != 0 || Volatile.Read(ref returned) != 1)
            throw new InvalidOperationException($"Unexpected completion state: result={result}, returned={returned}.");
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
