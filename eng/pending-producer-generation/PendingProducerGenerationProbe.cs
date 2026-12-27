using SharpLink.Client;

namespace SharpLink.UnitTests.Runtime;

[NotInParallel]
public sealed class PendingProducerGenerationProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments("progress")]
    [Arguments("token")]
    [Arguments("token-control")]
    [Arguments("retain")]
    public void DetachedReaderCannotUseReplacement(string path)
    {
        using var observed = new ManualResetEventSlim();
        using var detached = new ManualResetEventSlim();
        using var rechecking = new ManualResetEventSlim();
        using var recycled = new ManualResetEventSlim();
        var owner = new Owner();
        using var source = PendingRequestTableTestFixture.Create(1, owner);
        using var other = PendingRequestTableTestFixture.Create(1);
        var crossConnection = path is "progress" or "token";
        var destination = crossConnection ? other : source;
        // A producer paused after checking cancellation may reach progress
        // after a subsequent call already occupies the same inline cell.
        var first = Rent(source, out var requestedId);
        var active = first;
        var activeId = requestedId;
        if (crossConnection)
        {
            Cancel(source, requestedId, first);
            active = Rent(source, out activeId);
        }
        var original = PendingRequestTableTestFixture.CaptureSinglePendingCall(source);
        var accepted = false;
        Exception? failure = null;
        object? snapshot = null;
        if (path == "retain")
            owner.AfterRemoval = () =>
            {
                detached.Set();
                Wait(rechecking);
            };
        var reader = new Thread(() =>
        {
            try
            {
                PendingRequestTable.ProducerProbeDetached = () =>
                {
                    observed.Set();
                    Wait(detached);
                };
                PendingRequestTable.ProducerProbePause = call =>
                {
                    snapshot = call;
                    observed.Set();
                    rechecking.Set();
                    Wait(recycled);
                };
                if (path == "progress")
                    accepted = source.TryAcceptProducerProgress(requestedId, default);
                else if (path is "token" or "token-control")
                    accepted = !source.GetProducerCancellationToken(requestedId).IsCancellationRequested;
                else if (source.RetainInputProducer(requestedId) is { } retained)
                {
                    accepted = true;
                    source.ReleaseInputProducer(retained);
                }
            }
            catch (Exception exception) { failure = exception; }
        }) { IsBackground = true };
        reader.Start();
        Wait(observed);
        Cancel(source, activeId, active);
        owner.AfterRemoval = null;
        var replacement = Rent(destination, out var nextId);
        recycled.Set();
        if (!reader.Join(Timeout))
            throw new TimeoutException("Producer reader did not exit");
        if (failure is not null)
            throw new InvalidOperationException("Producer reader failed", failure);
        if (!ReferenceEquals(original, PendingRequestTableTestFixture.CaptureSinglePendingCall(destination)) ||
            !ReferenceEquals(snapshot, original) || !rechecking.IsSet || (nextId == requestedId) != crossConnection ||
            !destination.Contains(nextId) || source.ActiveInputProducerCount != 0)
            throw new InvalidOperationException("Probe did not exercise the required generation transition");
        Cancel(destination, nextId, replacement);
        if (accepted)
            throw new InvalidOperationException($"STALE_PENDING_PRODUCER_{path}");
    }

    private static RpcRequestOperation<int> Rent(PendingRequestTable table, out long id)
        => table.Rent(Int32Codec.Instance, PendingCallKind.ClientStreaming, default, default, out id);

    private static void Cancel(PendingRequestTable table, long id, RpcRequestOperation<int> operation)
    {
        if (!table.TryComplete(id, PendingCallCompletionReason.UserCancellation))
            throw new InvalidOperationException("Missing generation");
        try { _ = operation.AsValueTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected cancellation");
    }

    private static void Wait(ManualResetEventSlim signal)
    {
        if (!signal.Wait(Timeout))
            throw new TimeoutException("Missed producer barrier");
    }

    private sealed class Owner : IPendingCallOwner
    {
        internal Action? AfterRemoval;
        public void OnPendingCallRegistered() { }
        public void OnPendingCallCompleted(in PendingCallCompletion completion) => AfterRemoval?.Invoke();
        public void OnProducerCancellationCallbackFailed(Exception exception) => throw exception;
    }
}
