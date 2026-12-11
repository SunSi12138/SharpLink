namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private interface IRetryCancellation
    {
        static abstract bool CanRetain { get; }
        CancellationToken Caller { get; }
        Task<bool> WaitWithDeadlineAsync(SharpLinkClient client, TimeSpan delay, RpcDeadline deadline, bool last);
        void Release();
    }

    private readonly struct SingleRetryCancellation(CancellationToken caller) : IRetryCancellation
    {
        public static bool CanRetain => false;
        public CancellationToken Caller => caller;
        public Task<bool> WaitWithDeadlineAsync(SharpLinkClient client, TimeSpan delay, RpcDeadline deadline, bool last)
            => client.DelayRetryWithDeadlineAsync(delay, deadline, caller);
        public void Release() { }
    }

    private struct RepeatedTimedRetryCancellation(CancellationToken caller) : IRetryCancellation
    {
        private CancellationTokenSource? _parent;
        public static bool CanRetain => true;
        public readonly CancellationToken Caller => caller;

        public Task<bool> WaitWithDeadlineAsync(SharpLinkClient client, TimeSpan delay, RpcDeadline deadline, bool last)
        {
            // If this is the first actual backoff and also the last, keep the original one-wait lifetime.
            if (_parent is null && last)
                return client.DelayRetryWithDeadlineAsync(delay, deadline, caller);
            if (client._shutdownCts.IsCancellationRequested)
                throw CreateConnectionClosedException("Client has stopped.");
            _parent ??= CancellationTokenSource.CreateLinkedTokenSource(caller, client._shutdownCts.Token);
            return client.WaitForBorrowedRetryDelayAsync(delay, deadline, caller, _parent.Token);
        }

        public void Release()
        {
            _parent?.Dispose();
            _parent = null;
        }
    }

    private async Task<bool> WaitForBorrowedRetryDelayAsync(
        TimeSpan delay, RpcDeadline deadline, CancellationToken caller, CancellationToken parent)
    {
        try
        {
            return await SharpLinkTimer.DelayAsync(delay, deadline, _runtimeContext.TimeProvider, parent)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (WasRetryDelayStoppedByClient(caller))
        {
            throw CreateConnectionClosedException("Client has stopped.");
        }
    }
}
