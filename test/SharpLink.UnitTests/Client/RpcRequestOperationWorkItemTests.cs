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
    public async Task DuplicateRegistrationShouldPreserveFirstWaiterUntilConsumptionAndAllowReuse()
    {
        foreach (var completeFirst in new[] { false, true })
        {
            var returned = 0;
            var op = new RpcRequestOperation<int>(_ => Interlocked.Increment(ref returned));
            short token = 0;
            foreach (var flags in new[] { ValueTaskSourceOnCompletedFlags.None, ValueTaskSourceOnCompletedFlags.FlowExecutionContext })
            {
                if (completeFirst)
                    op.CompleteResponse(null);

                var state = new object();
                var invoked = 0;
                var observed = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                op.OnCompleted(value =>
                {
                    Interlocked.Increment(ref invoked);
                    observed.TrySetResult(value);
                }, state, token, flags);

                RejectDuplicateRegistrations(op, token);
                if (!completeFirst)
                    op.CompleteResponse(null);

                var actual = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                // Execute has cleared the callback fields but this version is still claimed.
                RejectDuplicateRegistrations(op, token);
                if (!ReferenceEquals(actual, state) || Volatile.Read(ref invoked) != 1 ||
                    op.GetResult(token) != 0 || Volatile.Read(ref returned) != token + 1)
                    throw new InvalidOperationException("First waiter lost its state or was not completed exactly once.");

                // A stale registration cannot reserve the next rental before its real waiter.
                RejectDuplicateRegistrations(op, token);
                token++;
            }
        }
    }

    private static void RejectDuplicateRegistrations(RpcRequestOperation<int> op, short token)
    {
        foreach (var flags in new[] { ValueTaskSourceOnCompletedFlags.None, ValueTaskSourceOnCompletedFlags.FlowExecutionContext })
        {
            try
            {
                op.OnCompleted(static _ => { }, null, token, flags);
            }
            catch (InvalidOperationException)
            {
                continue;
            }
            throw new InvalidOperationException($"Accepted a duplicate or stale {flags} continuation.");
        }
    }

    [Test]
    public async Task ConcurrentCompletionAndUnsafeRegistrationShouldDispatchOnceOffCompletionThread()
    {
        // Race 1: OnCompleted pauses before CAS -> CompleteResponse finishes -> OnCompleted resumes and queues once.
        {
            var returned = 0;
            var invoked = 0;
            var op = new RpcRequestOperation<int>(_ => Interlocked.Increment(ref returned));
            var task = op.AsValueTask();
            using var enteredBeforeCas = new ManualResetEventSlim();
            using var allowCas = new ManualResetEventSlim();
            var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var regTid = 0;
            var contTid = 0;
            var contIsTp = false;

            Exception? workerError = null;
            op.BeforeUnsafeRegisterCasForTests = () =>
            {
                enteredBeforeCas.Set();
                if (!allowCas.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Race 1 barrier timed out.");
            };

            var registrar = new Thread(() =>
            {
                try
                {
                    Volatile.Write(ref regTid, Environment.CurrentManagedThreadId);
                    var awaiter = task.ConfigureAwait(false).GetAwaiter();
                    awaiter.UnsafeOnCompleted(() =>
                    {
                        Interlocked.Increment(ref invoked);
                        Volatile.Write(ref contTid, Environment.CurrentManagedThreadId);
                        contIsTp = Thread.CurrentThread.IsThreadPoolThread;
                        done.TrySetResult(awaiter.GetResult());
                    });
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref workerError, ex);
                }
            })
            {
                IsBackground = true
            };
            registrar.Start();
            try
            {
                if (!enteredBeforeCas.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Registrar did not reach pre-CAS barrier.");

                op.BeforeUnsafeRegisterCasForTests = null;
                RejectDuplicateRegistrations(op, 0);
                op.CompleteResponse(null);
            }
            finally
            {
                allowCas.Set();
                if (!registrar.Join(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Race 1 registrar thread did not exit.");
            }
            if (Volatile.Read(ref workerError) is { } err1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(err1).Throw();

            var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (result != 0 || Volatile.Read(ref invoked) != 1 || Volatile.Read(ref returned) != 1 ||
                Volatile.Read(ref contTid) == Volatile.Read(ref regTid) || !contIsTp)
            {
                throw new InvalidOperationException(
                    $"Race 1 failed: result={result}, invoked={invoked}, returned={returned}, contIsTp={contIsTp}.");
            }
        }

        // Race 2: CompleteCore pauses in DispatchCompleting -> OnCompleted hands off via CAS (4->5) -> CompleteCore queues once.
        {
            var returned = 0;
            var invoked = 0;
            var op = new RpcRequestOperation<int>(_ => Interlocked.Increment(ref returned));
            var task = op.AsValueTask();
            using var enteredCompleting = new ManualResetEventSlim();
            using var allowFinish = new ManualResetEventSlim();
            var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var compTid = 0;
            var contTid = 0;
            var contIsTp = false;
            Exception? workerError = null;

            op.BeforeCompleteFinishForTests = () =>
            {
                enteredCompleting.Set();
                if (!allowFinish.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Race 2 barrier timed out.");
            };

            var completer = new Thread(() =>
            {
                try
                {
                    Volatile.Write(ref compTid, Environment.CurrentManagedThreadId);
                    op.CompleteResponse(null);
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref workerError, ex);
                }
            })
            {
                IsBackground = true
            };
            completer.Start();
            try
            {
                if (!enteredCompleting.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Completer did not reach Completing barrier.");

                var awaiter = task.ConfigureAwait(false).GetAwaiter();
                awaiter.UnsafeOnCompleted(() =>
                {
                    Interlocked.Increment(ref invoked);
                    Volatile.Write(ref contTid, Environment.CurrentManagedThreadId);
                    contIsTp = Thread.CurrentThread.IsThreadPoolThread;
                    done.TrySetResult(awaiter.GetResult());
                });
                RejectDuplicateRegistrations(op, 0);
            }
            finally
            {
                allowFinish.Set();
                if (!completer.Join(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Race 2 completer thread did not exit.");
            }
            if (Volatile.Read(ref workerError) is { } err2)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(err2).Throw();

            var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (result != 0 || Volatile.Read(ref invoked) != 1 || Volatile.Read(ref returned) != 1 ||
                Volatile.Read(ref contTid) == Volatile.Read(ref compTid) || !contIsTp)
            {
                throw new InvalidOperationException(
                    $"Race 2 failed: result={result}, invoked={invoked}, returned={returned}, contIsTp={contIsTp}.");
            }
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
