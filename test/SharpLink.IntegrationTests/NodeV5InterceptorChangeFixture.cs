namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Count holds its last item in HeldInbound.Add. Let independent unary
    // probes run on the same service while that stream is still in flight.
    private sealed class InterceptorCounter : HeldInbound, INodeV5Counter
    {
        ValueTask<int> INodeV5Counter.Add(int value, CancellationToken cancellationToken) => new(value);
    }

    private sealed class InterceptorOffer(SharpLinkNode node, int offset)
    {
        internal int Enumerations;
        private Action? _prepared;

        internal IEnumerable<SharpLinkInterceptorRegistration> Stages()
        {
            Check(!NodeChangeGate(node).IsHeldByCurrentThread, "The node locked the application iterator.");
            Interlocked.Increment(ref Enumerations);
            yield return SharpLinkInterceptorRegistration.Response<int>((value, _) => value + offset);
            yield return SharpLinkInterceptorRegistration.ResponseMessages<int>((value, _) => value + offset);
            _prepared?.Invoke();
        }

        internal ChangeWrite<ChangeReceipt> Write(bool outbound, bool useTry, string condition,
            RpcChangeRevision stamp, CancellationToken token)
        {
            long? revision = condition == "number" ? stamp.Revision : null;
            return condition == "stamp"
                ? new(useTry, () => node.ReplaceInterceptorsAsync(Stages(), stamp, outbound, token),
                    () => node.TryReplaceInterceptorsAsync(Stages(), stamp, outbound, token))
                : new(useTry, () => node.ReplaceInterceptorsAsync(Stages(), outbound, revision, token),
                    () => node.TryReplaceInterceptorsAsync(Stages(), outbound, revision, token));
        }

        // The last MoveNext has yielded all the registrations. Keep it open
        // until another thread has completed the competing transition.
        internal async Task AtEnumerationAsync(Func<Task> reject, Func<Task> interrupt, CancellationToken ct)
        {
            using var resume = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _prepared = () =>
            {
                Check(!NodeChangeGate(node).IsHeldByCurrentThread, "The node locked the end of enumeration.");
                entered.SetResult();
                resume.Wait(ct);
            };
            var pending = Task.Factory.StartNew(reject, CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            try
            {
                await Task.WhenAny(entered.Task, pending).WaitAsync(ct);
                Check(entered.Task.IsCompletedSuccessfully && !pending.IsCompleted, "Missed the interceptor barrier.");
                ChangeJournal.Current?.Step("enumerationPaused", new { Enumerations, pending.IsCompleted });
                await interrupt();
                Check(!pending.IsCompleted, "The writer escaped its paused iterator.");
            }
            finally
            {
                ChangeJournal.Current?.Step("resumeEnumeration");
                resume.Set();
                await pending.WaitAsync(ct);
            }
        }
    }

    private static void CheckInterceptorHistory(SharpLinkNode node, Guid owner, List<ChangeReceipt> expected)
    {
        // Only this node's interceptor publications count. Stop also records
        // a service withdrawal, with a different owner and retirement.
        var history = SingleChangeManifest.History(node).Where(item => item.RegistrationId == owner).ToArray();
        Check(owner != Guid.Empty && history.Length == expected.Count &&
            node.InterceptorRevisionStamp == new RpcChangeRevision(node.PublisherEpoch, owner, expected.Count) &&
            history.Select(item => item.OperationId).Distinct().Count() == expected.Count,
            "Interceptor history and the shared revision diverged.");
        for (var i = 0; i < expected.Count; i++)
        {
            var receipt = expected[i];
            Check(receipt.OperationId != Guid.Empty && receipt.AffectedContracts.Count == 0 &&
                receipt.RevisionStamp == new RpcChangeRevision(node.PublisherEpoch, owner, i + 1) &&
                ReferenceEquals(history[i], receipt) && ReferenceEquals(node.GetChange(receipt.OperationId), receipt) &&
                ReferenceEquals(node.TryGetChange(receipt.OperationId).Value, receipt),
                "Interceptor publication lost its original receipt.");
        }
    }

    private static void CheckInterceptorStream(ChangeReceipt receipt)
        => Check(receipt.Retirement is { RemainingCalls: 1, RemainingStreams: 1, ReferencesReleased: false } &&
            !receipt.Retirement.WhenReleased.IsCompleted, "The displaced stream lost its interceptor lease.");
}
