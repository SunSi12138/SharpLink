using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public sealed class RpcRequestOperationNotificationTests
{
    [Test]
    public void ReentrantContextFailureShouldReleaseTheConsumedOperation()
    {
        VerifyReentrantContextFailure(completeFirst: false);
        VerifyReentrantContextFailure(completeFirst: true);
    }

    [Test]
    [Arguments(true, ValueTaskSourceStatus.Succeeded)]
    [Arguments(false, ValueTaskSourceStatus.Succeeded)]
    [Arguments(false, ValueTaskSourceStatus.Faulted)]
    [Arguments(false, ValueTaskSourceStatus.Canceled)]
    public async Task ReentrantCompletionShouldPreserveTheOutcomeAndReleaseLogicalOwnerOnce(
        bool completeFirst, ValueTaskSourceStatus status)
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        Interlocked.Increment(ref LogicalCalls(client));
        VerifyReentrantContextFailure(completeFirst, client, status);
        if (LogicalCalls(client) != 0)
            throw new InvalidOperationException("The logical call was not released exactly once.");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLogicalInvocations")]
    private static extern ref int LogicalCalls(SharpLinkClient client);

    private static void VerifyReentrantContextFailure(
        bool completeFirst,
        SharpLinkClient? owner = null,
        ValueTaskSourceStatus status = ValueTaskSourceStatus.Succeeded)
    {
        Exception? responseError = status switch
        {
            ValueTaskSourceStatus.Succeeded => null,
            ValueTaskSourceStatus.Faulted => new InvalidDataException("Response failed."),
            ValueTaskSourceStatus.Canceled => new OperationCanceledException(new CancellationToken(canceled: true)),
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };
        var returns = 0;
        var calls = 0;
        var op = new RpcRequestOperation<int>(_ => returns++);
        op.SetLogicalOwner(owner);
        op.Initialize(1, Int32Codec.Instance);
        if (responseError is null)
            Decode(op, 59);
        if (owner is not null && LogicalCalls(owner) != 1)
            throw new InvalidOperationException("The call was released before completion.");
        var failure = new InvalidOperationException("Failed to finish posting.");
        // Completing before context registration publishes directly. Registering first forces the core.
        if (completeFirst)
            op.CompleteResponse(responseError);
        try
        {
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new ThrowAfterPostContext(failure));
                op.OnCompleted(_ =>
                {
                    calls++;
                    if (owner is not null && LogicalCalls(owner) != 0)
                        throw new InvalidOperationException("The callback ran before logical completion.");
                    if (op.GetStatus(0) != status)
                        throw new InvalidOperationException("The callback observed the wrong completion status.");
                    try
                    {
                        if (op.GetResult(0) != 59 || responseError is not null)
                            throw new InvalidOperationException("The callback lost the response.");
                    }
                    catch (Exception error) when (ReferenceEquals(error, responseError)) { }
                    if (returns != 0)
                        throw new InvalidOperationException("The operation was reused during Post.");
                    Reject(() => op.GetResult(0));
                }, null, 0, ValueTaskSourceOnCompletedFlags.UseSchedulingContext);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }

            if (!completeFirst)
                op.CompleteResponse(responseError);
            throw new InvalidOperationException("Lost the context failure.");
        }
        catch (Exception error) when (ReferenceEquals(error, failure)) { }
        if (calls != 1 || returns != 1 || op.GetStatus(1) != ValueTaskSourceStatus.Pending)
            throw new InvalidOperationException("Context failure stranded or returned a live operation.");
    }

    private sealed class ThrowAfterPostContext(Exception failure) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            callback(state);
            throw failure;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PollingDuringPublicationShouldBarNewObserversAndDeferReuse(bool captureContext)
    {
        var returns = 0;
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var op = new RpcRequestOperation<int>(_ => Interlocked.Increment(ref returns));
        op.Initialize(1, Int32Codec.Instance);
        Decode(op, 29);
        if (captureContext)
            op.OnCompleted(static state => ((TaskCompletionSource)state!).SetResult(), posted, 0,
                ValueTaskSourceOnCompletedFlags.FlowExecutionContext);

        op.BeforeCompleteFinishForTests = () =>
        {
            op.BeforeCompleteFinishForTests = null;
            if (op.GetResult(0) != 29 || returns != 0)
                throw new InvalidOperationException("The publisher lost ownership of the operation.");
            Reject(() => op.GetResult(0));
            Reject(() => op.OnCompleted(static _ => { }, null, 0, ValueTaskSourceOnCompletedFlags.None));
            Reject(() => op.OnCompleted(static _ => { }, null, 0, ValueTaskSourceOnCompletedFlags.FlowExecutionContext));
        };
        op.CompleteResponse(null);
        if (returns != 1 || op.GetStatus(1) != ValueTaskSourceStatus.Pending)
            throw new InvalidOperationException("The last publisher did not release the operation exactly once.");
        if (captureContext)
            await posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static void Reject(Action attempt)
    {
        try { attempt(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Accepted another observer after result consumption.");
    }

    [Test]
    [Arguments("before")]
    [Arguments("during")]
    [Arguments("after")]
    [Arguments("registration-race")]
    public void PollingBeforeDispatchPreservesTheNotificationAcrossReuse(string registration)
    {
        VerifyNotification(registration, failure: null);
        VerifyNotification(registration, new InvalidDataException("Response failed."));
        VerifyNotification(registration, new IOException("Transport failed."), transportFailure: true);
        VerifyNotification(registration, new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
            SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue, "queue full"), freshWireError: true);
    }

    private static void VerifyNotification(string registration, Exception? failure, bool transportFailure = false,
        bool freshWireError = false)
    {
        var posts = new Queue<IThreadPoolWorkItem>();
        var firstState = new object();
        var secondState = new object();
        object? firstObserved = null;
        object? secondObserved = null;
        var firstCalls = 0;
        var secondCalls = 0;
        var returns = 0;
        var op = new RpcRequestOperation<int>(returned =>
        {
            // Immediately reuse this exact instance. The old worker must already
            // own both its callback and its state before it makes the rental available.
            if (++returns != 1)
                return;
            returned.Initialize(2, Int32Codec.Instance);
            returned.EnqueueForTests = posts.Enqueue;
            returned.OnCompleted(state =>
            {
                secondCalls++;
                secondObserved = state;
            }, secondState, 1, ValueTaskSourceOnCompletedFlags.None);
        })
        {
            EnqueueForTests = posts.Enqueue
        };
        op.Initialize(1, Int32Codec.Instance);
        if (failure is null)
            Decode(op, 41);

        void Register()
        {
            op.OnCompleted(state =>
            {
                firstCalls++;
                firstObserved = state;
            }, firstState, 0, ValueTaskSourceOnCompletedFlags.None);
        }

        void Complete()
        {
            if (freshWireError)
                ((IRpcOperation)op).PrepareFreshWireError((SharpLinkException)failure!);
            if (transportFailure || freshWireError)
                op.SetError(failure!);
            else
                op.CompleteResponse(failure);
        }

        // Only the poller consumes the result. Its notification may still be
        // waiting for the producer to finish the handoff, or waiting in the queue.
        void Poll()
        {
            var expected = failure is null ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Faulted;
            if (op.GetStatus(0) != expected)
                throw new InvalidOperationException("The completion was not visible to the poller.");
            try
            {
                if (op.GetResult(0) != 41 || failure is not null)
                    throw new InvalidOperationException("The first result was lost.");
            }
            catch (Exception error) when (ReferenceEquals(error, failure)) { }
            if (returns != 0 || firstCalls != 0 || secondCalls != 0)
                throw new InvalidOperationException("The operation escaped while its notification was still attached.");
            Reject(() => op.GetResult(0));
            Reject(() => op.OnCompleted(static _ => { }, null, 0, ValueTaskSourceOnCompletedFlags.None));
        }

        switch (registration)
        {
            case "before":
                Register();
                Complete();
                Poll();
                break;
            case "during":
                op.BeforeCompleteFinishForTests = () =>
                {
                    op.BeforeCompleteFinishForTests = null;
                    Register();
                    Poll();
                };
                Complete();
                break;
            case "after":
                Complete();
                Register();
                Poll();
                break;
            case "registration-race":
                op.BeforeUnsafeRegisterCasForTests = () =>
                {
                    op.BeforeUnsafeRegisterCasForTests = null;
                    Complete();
                };
                Register();
                Poll();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(registration));
        }

        ExecuteOnlyPost(posts);
        if (firstCalls != 1 || !ReferenceEquals(firstObserved, firstState) || secondCalls != 0 ||
            returns != 1 || op.GetStatus(1) != ValueTaskSourceStatus.Pending)
            throw new InvalidOperationException("The first notification interfered with the next rental.");

        Reject(() => op.GetStatus(0));
        Reject(() => op.GetResult(0));
        Decode(op, 73);
        op.CompleteResponse(null);
        ExecuteOnlyPost(posts);
        if (firstCalls != 1 || secondCalls != 1 || !ReferenceEquals(secondObserved, secondState) || returns != 1)
            throw new InvalidOperationException("The next notification was lost, replayed or misrouted.");
        if (op.GetResult(1) != 73 || returns != 2 || posts.Count != 0)
            throw new InvalidOperationException("The next rental did not complete and return exactly once.");
    }

    [Test]
    public void PublishingFreshWireErrorsShouldAllocateNothingBeyondTheException()
    {
        var op = new RpcRequestOperation<int>(static _ => { });
        IRpcOperation publisher = op;
        for (short token = 0; token < 128; token++)
        {
            op.Initialize(token + 1, Int32Codec.Instance);
            var failure = new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue, "queue full");
            var before = GC.GetAllocatedBytesForCurrentThread();
            publisher.PrepareFreshWireError(failure);
            if (op.GetStatus(token) != ValueTaskSourceStatus.Pending)
                throw new InvalidOperationException("Staging an error published the result too early.");
            publisher.SetError(failure);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (token >= 64 && allocated != 0)
                throw new InvalidOperationException($"Publishing the wire error allocated {allocated} bytes.");
            if (op.GetStatus(token) != ValueTaskSourceStatus.Faulted)
                throw new InvalidOperationException("A wire error must fault the operation.");
            try
            {
                _ = op.GetResult(token);
                throw new InvalidOperationException("The wire error was lost.");
            }
            catch (SharpLinkException error) when (ReferenceEquals(error, failure)) { }
        }
    }

    private static void Decode(RpcRequestOperation<int> op, int value)
    {
        var payload = new ReadOnlySequence<byte>(BitConverter.GetBytes(value));
        if (op.TryDeserializeResponse(ref payload) is { } error)
            throw new InvalidOperationException("Could not prepare the response.", error);
    }

    private static void ExecuteOnlyPost(Queue<IThreadPoolWorkItem> posts)
    {
        if (posts.Count != 1)
            throw new InvalidOperationException($"Expected one notification, observed {posts.Count}.");
        posts.Dequeue().Execute();
        if (posts.Count != 0)
            throw new InvalidOperationException("Notification execution posted a duplicate.");
    }
}
