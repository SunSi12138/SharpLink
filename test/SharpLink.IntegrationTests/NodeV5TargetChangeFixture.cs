namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Hold application code outside the publication lock. An empty target
    // allows the same test to observe every path without network timing.
    private sealed class TargetCopyBarrier(SharpLinkNode node, bool hold, CancellationToken guard)
        : IReadOnlyList<string>, IDisposable
    {
        private readonly ManualResetEventSlim _resume = new();
        private readonly TaskCompletionSource _copy = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _copies;
        public int Count => 0;
        public string this[int index] => throw new ArgumentOutOfRangeException(nameof(index));
        internal int Copies => Volatile.Read(ref _copies);
        public IEnumerator<string> GetEnumerator()
        {
            Check(!NodeChangeGate(node).IsHeldByCurrentThread, "Target options were copied under the node gate.");
            Interlocked.Increment(ref _copies);
            ChangeJournal.Current?.Step("copy", new { Copies, hold });
            _copy.TrySetResult();
            if (hold) _resume.Wait(guard);
            yield break;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        internal async Task InterruptAsync(Func<Task> write, Action interrupt)
        {
            var writer = Task.Run(write, guard);
            try
            {
                if (await Task.WhenAny(writer, _copy.Task).WaitAsync(guard) == writer) await writer;
                Check(_copy.Task.IsCompletedSuccessfully && !writer.IsCompleted && Copies == 1,
                    "The target writer did not stop while preparing its snapshot.");
                interrupt();
                Check(!writer.IsCompleted, "The writer finished before the snapshot was released.");
            }
            finally
            {
                ChangeJournal.Current?.Step("resumeCopy", new { writer.IsCompleted });
                _resume.Set();
                await writer.WaitAsync(guard);
            }
        }

        public void Dispose() => _resume.Dispose();
    }

    private sealed class TargetPublication(RpcTarget target, RpcChangeRevision stamp, string operation, bool useTry,
        CancellationToken token)
    {
        private int _resolutions;
        internal int Resolutions => Volatile.Read(ref _resolutions);
        internal bool Removes => operation.StartsWith("remove", StringComparison.Ordinal);
        internal bool Refreshes => operation.StartsWith("refresh", StringComparison.Ordinal);
        internal bool Implicit => operation.EndsWith("Implicit", StringComparison.Ordinal);

        internal ChangeWrite<ChangeReceipt> Write(NodeTargetOptions options, TimeSpan timeout)
        {
            long? revision = Implicit ? null : stamp.Revision;
            ValueTask<NodeTargetResolution> Resolve(CancellationToken _)
            {
                Interlocked.Increment(ref _resolutions);
                ChangeJournal.Current?.Step("resolve", Resolutions);
                return new(new NodeTargetResolution(42, options));
            }

            async ValueTask<ChangeReceipt> Refresh()
            {
                var receipt = Implicit
                    ? await target.RefreshAsync(Resolve, timeout, token)
                    : await target.RefreshAsync(Resolve, timeout, stamp, token);
                return receipt ?? throw new InvalidOperationException("A fresh resolution was ignored.");
            }

            if (Refreshes)
                return new(useTry, Refresh, () => Implicit
                    ? target.TryRefreshAsync(Resolve, timeout, token)
                    : target.TryRefreshAsync(Resolve, timeout, stamp, token));
            var full = operation.EndsWith("Stamp", StringComparison.Ordinal);
            if (Removes)
                return new(useTry, () => full ? target.RemoveAsync(stamp, token) : target.RemoveAsync(revision, token),
                    () => full ? target.TryRemoveAsync(stamp, token) : target.TryRemoveAsync(revision, token));
            return new(useTry, () => full
                ? target.ReplaceAsync(options, timeout, stamp, token)
                : target.ReplaceAsync(options, timeout, revision, token), () => full
                ? target.TryReplaceAsync(options, timeout, stamp, token)
                : target.TryReplaceAsync(options, timeout, revision, token));
        }
    }

    private static void CheckTargetReceipt(SharpLinkNode node, ChangeReceipt receipt, RpcChangeRevision stamp)
    {
        Check(receipt.OperationId != Guid.Empty && receipt.RevisionStamp == stamp &&
            stamp.RegistrationId != Guid.Empty && stamp.PublisherEpoch == node.PublisherEpoch &&
            ReferenceEquals(node.TryGetChange(receipt.OperationId).Value, receipt),
            "The target receipt was lost, rewritten or associated with the wrong owner.");
    }

    // An uncooperative resolver keeps its old target alive even once the
    // observer has returned. Its result must never change the next snapshot.
    private sealed class TargetTail(RpcTarget target, CancellationToken guard)
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<NodeTargetResolution> _resume =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<ChangeReceipt?>? _writer;
        private int _exits;

        internal async Task BeginAsync()
        {
            _writer = target.RefreshAsync(async _ =>
            {
                _started.SetResult();
                try { return await _resume.Task.WaitAsync(guard); }
                finally { Interlocked.Increment(ref _exits); }
            }, Timeout.InfiniteTimeSpan, target.RevisionStamp, guard).AsTask();
            if (await Task.WhenAny(_writer, _started.Task).WaitAsync(guard) == _writer) await _writer;
            Check(_started.Task.IsCompletedSuccessfully && !_writer.IsCompleted, "The resolver was not suspended.");
            ChangeJournal.Current?.Step("resolverHeld", new { _writer.IsCompleted });
        }

        internal async Task CheckHeldAsync(ChangeReceipt receipt)
        {
            await ExpectAsync<RpcChangeException>(() => _writer!.WaitAsync(guard), e => e.Code == RpcChangeCode.Conflict);
            var retired = receipt.Retirement;
            await CancelChangeObserversAsync(retired, guard);
            ChangeJournal.Current?.Step("resolverExits", Volatile.Read(ref _exits));
            ChangeJournal.Current?.Drain("held", retired);
            Check(Volatile.Read(ref _exits) == 0 && !retired.WhenReleased.IsCompleted && !retired.ReferencesReleased,
                "Retirement lost the resolver or followed the cancellation of an observer.");
        }

        internal void Release()
        {
            ChangeJournal.Current?.Step("resumeResolver");
            _resume.TrySetResult(new(77, new([])));
        }

        internal async Task CheckReleasedAsync(ChangeReceipt receipt)
        {
            await receipt.Retirement.WaitAsync(guard);
            Check(Volatile.Read(ref _exits) == 1 && receipt.Retirement.ReferencesReleased &&
                receipt.Retirement.RemainingCalls == 0 && receipt.Retirement.RemainingStreams == 0,
                "The old target resolver did not release its only physical reference.");
            ChangeJournal.Current?.Step("resolverExits", Volatile.Read(ref _exits));
            ChangeJournal.Current?.Drain("released", receipt.Retirement);
        }
    }
}
