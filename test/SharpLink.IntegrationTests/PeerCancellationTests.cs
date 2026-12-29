using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed class PeerCancellationTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task CancellationAndDeadlineAreIndependentForEachDirection(bool stream, bool expire)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new Endpoint(1);
        var worker = new Endpoint(2);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseTimeProvider(hub.Clock).UsePeerDeadlinePropagation()
            .AddService<IPeerCancellation>(hub)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseTimeProvider(worker.Clock).UsePeerDeadlinePropagation().UseRequestTimeout()
            .AddService<IPeerCancellation>(worker).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var reverse = peer.GetProxy<IPeerCancellation>();
        var forward = client.GetProxy<IPeerCancellation>();

        using var toHub = new CancellationTokenSource();
        using var toWorker = new CancellationTokenSource();
        var first = InvokeAsync(forward, worker.Clock, 2, toHub.Token);
        var second = InvokeAsync(reverse, hub.Clock, 6, toWorker.Token);
        try
        {
            await Task.WhenAll(hub.Started.Task, worker.Started.Task).WaitAsync(ct);
            // The listener clock remains frozen. Only a Cancel frame can stop
            // its handler. The opposite call still has four seconds to run.
            if (expire)
                worker.Clock.Advance(TimeSpan.FromSeconds(2));
            else
                toHub.Cancel();
            await first.WaitAsync(ct);
            await hub.Cancelled.Task.WaitAsync(ct);
            if (second.IsCompleted || worker.Cancelled.Task.IsCompleted)
                throw new InvalidOperationException("A terminal crossed the request-ID parity boundary.");
            if (await forward.PingAsync(ct) != 1 || await reverse.PingAsync(ct) != 2)
                throw new InvalidOperationException("Live traffic was redirected during cancellation.");

            if (expire)
                hub.Clock.Advance(TimeSpan.FromSeconds(6));
            else
                toWorker.Cancel();
            await second.WaitAsync(ct);
            await worker.Cancelled.Task.WaitAsync(ct);
        }
        finally
        {
            toHub.Cancel();
            toWorker.Cancel();
        }

        if (peer.State != PeerSessionState.Active ||
            await forward.PingAsync(ct) != 1 || await reverse.PingAsync(ct) != 2)
            throw new InvalidOperationException("A terminal broke the original peer connection.");

        async Task InvokeAsync(IPeerCancellation target, ManualTimeProvider clock, int seconds, CancellationToken token)
        {
            var parent = expire
                ? new SharpLinkParentDeadline(RpcDeadline.Create(TimeSpan.FromSeconds(seconds), clock), clock)
                : default;
            try
            {
                if (stream)
                {
                    await foreach (var item in target.StreamAsync(token, parent))
                        if (item is not (1 or 2))
                            throw new InvalidOperationException("Bad stream payload.");
                }
                else
                    await target.WaitAsync(token, parent);
                throw new InvalidOperationException("A held call reported normal completion.");
            }
            catch (SharpLinkException error) when (expire && error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            catch (SharpLinkException error) when (!expire && token.IsCancellationRequested &&
                                                  error.Code == SharpLinkErrorCode.Cancelled)
            { }
            catch (OperationCanceledException) when (!expire && token.IsCancellationRequested) { }
        }
    }

    private sealed class Endpoint(int id) : IPeerCancellation
    {
        internal readonly ManualTimeProvider Clock = new();
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<int> PingAsync(CancellationToken ct) => ValueTask.FromResult(id);

        public ValueTask WaitAsync(CancellationToken ct, SharpLinkParentDeadline parent = default) => HoldAsync(ct);

        public async IAsyncEnumerable<int> StreamAsync(
            [EnumeratorCancellation] CancellationToken ct, SharpLinkParentDeadline parent = default)
        {
            yield return id;
            await HoldAsync(ct);
        }

        private async ValueTask HoldAsync(CancellationToken ct)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
        }
    }
}

[RpcContract]
public interface IPeerCancellation : IService
{
    ValueTask<int> PingAsync(CancellationToken ct);
    ValueTask WaitAsync(CancellationToken ct, SharpLinkParentDeadline parent = default);
    IAsyncEnumerable<int> StreamAsync(CancellationToken ct, SharpLinkParentDeadline parent = default);
}
