using SharpLink.UnitTests.Runtime;
using static SharpLink.IntegrationTests.DirectionalCreditIntegrationTests;

namespace SharpLink.IntegrationTests;

public sealed class PeerStreamCancellationTests
{
    private const int Item = sizeof(int);
    private const int Window = 4 * Item;

    [Test]
    [Arguments("upload", false)]
    [Arguments("upload", true)]
    [Arguments("named", false)]
    [Arguments("named", true)]
    [Arguments("named-both", false)]
    [Arguments("named-both", true)]
    [Arguments("duplex", false)]
    [Arguments("duplex", true)]
    [Arguments("notice", false)]
    [Arguments("notice", true)]
    public async Task OpposingCreditBlockedProducersRetireIndependentlyAndRecover(string shape, bool expire)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new Endpoint(100);
        var worker = new Endpoint(200);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseTimeProvider(hub.Clock).UseRuntime(Configure)
            .AddService<IPeerFlowProbe>(hub).OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseTimeProvider(worker.Clock).UseRuntime(Configure).UseRequestTimeout()
            .AddService<IPeerFlowProbe>(worker).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        using var forward = new Call(shape, expire, client.GetProxy<IPeerFlowProbe>(), worker.Clock, hub, pair.Forward, 1);
        using var reverse = new Call(shape, expire, peer.GetProxy<IPeerFlowProbe>(), hub.Clock, worker, pair.Reverse, 3);
        var toHub = forward.StartAsync();
        var toWorker = reverse.StartAsync();
        try
        {
            await Task.WhenAll(forward.WaitForBlockAsync(ct), reverse.WaitForBlockAsync(ct)).WaitAsync(ct);
            Require((forward.Request & 1) == 1 && (reverse.Request & 1) == 0);
            // A complete upload with four credit exchanges and a Unary reply
            // must pass the existing waiters in each direction.
            await Task.WhenAll(forward.CheckLiveAsync(ct), reverse.CheckLiveAsync(ct)).WaitAsync(ct);
            await forward.TerminateAsync(toHub, ct);
            Require(!toWorker.IsCompleted && !worker.Exited.Task.IsCompleted);
            await reverse.CheckLiveAsync(ct);
            await reverse.TerminateAsync(toWorker, ct);
            await Task.WhenAll(forward.RecoverAsync(ct), reverse.RecoverAsync(ct)).WaitAsync(ct);
            Require(peer.State == PeerSessionState.Active && server.Peers.ActiveSessionCount == 1);
        }
        finally
        {
            forward.Abort();
            reverse.Abort();
            await Task.WhenAll(toHub, toWorker).WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        static void Configure(SharpLinkRuntimeOptions options)
        {
            options.FlowControl.StreamReceiveWindowBytes = Item;
            options.FlowControl.ConnectionReceiveWindowBytes = Window;
        }
    }

    private sealed class Call(string shape, bool expire, IPeerFlowProbe proxy, ManualTimeProvider clock,
        Endpoint target, PeerFlowDirection direction, int seconds) : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Input _left = new(0);
        private readonly Input _right = new(10);
        private readonly TaskCompletionSource _readTerminal = Signal();
        internal long Request { get; private set; }
        private bool Named => shape is "named" or "named-both";

        internal async Task StartAsync()
        {
            var ct = _stop.Token;
            var deadline = expire
                ? new SharpLinkParentDeadline(RpcDeadline.Create(TimeSpan.FromSeconds(seconds), clock), clock)
                : default;
            try
            {
                switch (shape)
                {
                    case "upload":
                        await proxy.UploadAsync(true, _left.Items(), ct, deadline);
                        break;
                    case "named" or "named-both":
                        await proxy.NamedAsync(true, _left.Items(), _right.Items(), ct, deadline);
                        break;
                    case "duplex":
                        await using (var stream = proxy.DuplexAsync(true, _left.Items(), ct, deadline).GetAsyncEnumerator())
                        {
                            Require(await stream.MoveNextAsync() && stream.Current == target.Id);
                            await _readTerminal.Task;
                            while (await stream.MoveNextAsync())
                                Require(stream.Current == target.Id + 1);
                        }
                        break;
                    case "notice":
                        await proxy.NotifyAsync(true, _left.Items(), ct, deadline);
                        break;
                    default: throw new ArgumentOutOfRangeException(nameof(shape));
                }
                throw new InvalidOperationException("A credit-blocked producer reported success.");
            }
            catch (SharpLinkException e) when (expire && e.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            catch (SharpLinkException e) when (!expire && ct.IsCancellationRequested && e.Code == SharpLinkErrorCode.Cancelled) { }
            catch (OperationCanceledException) when (!expire && ct.IsCancellationRequested) { }
        }

        internal async Task WaitForBlockAsync(CancellationToken ct)
        {
            await target.Started.Task.WaitAsync(ct);
            var count = Named ? 2 : 1;
            await UntilAsync(() => direction.ClientFlow.PendingSendCreditWaiterCount == count, ct);
            var held = ReadWaiting(direction.ClientFlow);
            var left = held.Single(wait => wait.Direction == 1);
            Request = left.Request;
            Require(Request != 0 && direction.ClientFlow.SendConnectionCredit == Window - count * Item);

            if (Named)
            {
                var right = held.Single(wait => wait.Direction == 2);
                Require(right.Request == Request && !ReferenceEquals(left.Owner, right.Owner));
                if (shape == "named-both")
                    return;
                target.AllowRight.TrySetResult();
                await target.RightEof.Task.WaitAsync(ct);
                await UntilAsync(() => _right.Exits == 1 && direction.ClientFlow.SendConnectionCredit == Window - Item, ct);
                var remaining = ReadWaiting(direction.ClientFlow).Single();
                Require(remaining.Direction == 1 && ReferenceEquals(remaining.Owner, left.Owner));
            }
            if (shape == "duplex")
            {
                // The service offers a third item only after the consumer has
                // refunded item one. Item two now owns the entire output window.
                await target.ThirdOffered.Task.WaitAsync(ct);
                await UntilAsync(() => direction.ServerFlow.PendingSendCreditWaiterCount == 1, ct);
                var output = ReadWaiting(direction.ServerFlow).Single();
                Require(output.Request == Request && output.Direction == 0);
                Require(direction.ServerFlow.SendConnectionCredit == Window - Item);
            }
        }

        internal async Task CheckLiveAsync(CancellationToken ct)
        {
            Require(await proxy.PingAsync(ct) == target.Id);
            var other = new Input(0);
            Require(await proxy.UploadAsync(false, other.Items(), ct) == target.Id + 6);
            var remaining = shape == "named-both" ? 2 : 1;
            await UntilAsync(() => other.Exits == 1 &&
                direction.ClientFlow.SendConnectionCredit == Window - remaining * Item, ct);
            var waiters = ReadWaiting(direction.ClientFlow);
            Require(waiters.Count == remaining && waiters.All(waiter => waiter.Request == Request));
            var original = waiters.Single(waiter => waiter.Direction == 1);
            Require(original.Request == Request && original.Direction == 1 && _left.Exits == 0);
        }

        internal async Task TerminateAsync(Task call, CancellationToken ct)
        {
            // Only the sender's clock advances. The receiving handler cannot
            // reach its own deadline and must be retired by the wire terminal.
            if (expire)
                clock.Advance(TimeSpan.FromSeconds(seconds));
            else
                _stop.Cancel();
            _readTerminal.TrySetResult();
            await call.WaitAsync(ct);
            await target.Exited.Task.WaitAsync(ct);
            await UntilAsync(() => direction.Clean && _left.Exits == 1, ct);
            Require(_right.Exits == (Named ? 1 : 0));
        }

        internal async Task RecoverAsync(CancellationToken ct)
        {
            var left = new Input(0);
            var right = new Input(10);
            switch (shape)
            {
                case "upload":
                    Require(await proxy.UploadAsync(false, left.Items(), ct) == target.Id + 6);
                    break;
                case "named" or "named-both":
                    Require(await proxy.NamedAsync(false, left.Items(), right.Items(), ct) == target.Id + 52);
                    break;
                case "duplex":
                    var count = 0;
                    await foreach (var item in proxy.DuplexAsync(false, left.Items(), ct))
                        Require(item == target.Id + count++);
                    Require(count == 4);
                    break;
                case "notice":
                    // The client has completed its producer; the handler has
                    // deliberately not finished and there is no application ACK.
                    await proxy.NotifyAsync(false, left.Items(), ct);
                    Require(await target.Notified.Task.WaitAsync(ct) == target.Id + 6);
                    Require(!target.NoticeDone.Task.IsCompleted);
                    target.AllowNoticeExit.TrySetResult();
                    await target.NoticeDone.Task.WaitAsync(ct);
                    await CheckPlainOneWayAsync(ct);
                    break;
            }
            await UntilAsync(() => direction.Clean && left.Exits == 1, ct);
            Require(right.Exits == (Named ? 1 : 0));
        }

        private async Task CheckPlainOneWayAsync(CancellationToken ct)
        {
            // Plain OneWay has no pending response. Only test cancellation
            // before publication and observe delivery separately at the service.
            if (expire)
            {
                var deadline = new SharpLinkParentDeadline(RpcDeadline.Create(TimeSpan.FromSeconds(1), clock), clock);
                clock.Advance(TimeSpan.FromSeconds(1));
                try
                {
                    await proxy.PostAsync(-1, ct, deadline);
                    throw new InvalidOperationException("An expired OneWay was accepted.");
                }
                catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            }
            else
            {
                try
                {
                    await proxy.PostAsync(-1, new CancellationToken(canceled: true));
                    throw new InvalidOperationException("An already cancelled OneWay was accepted.");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }

            await proxy.PostAsync(target.Id, ct);
            Require(await target.Posted.Task.WaitAsync(ct) == target.Id);
            await UntilAsync(() => direction.Clean, ct);
            Require(Volatile.Read(ref target.Posts) == 1);
        }

        internal void Abort()
        {
            _stop.Cancel();
            _readTerminal.TrySetResult();
            target.AllowRight.TrySetResult();
            target.AllowNoticeExit.TrySetResult();
        }

        public void Dispose() => _stop.Dispose();
    }

    private sealed class Input(int first)
    {
        private int _exits;
        internal int Exits => Volatile.Read(ref _exits);
        internal async IAsyncEnumerable<int> Items([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            try
            {
                for (var i = 0; i < 4; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return first + i;
                }
            }
            finally { Interlocked.Increment(ref _exits); }
        }
    }

    private sealed class Endpoint(int id) : IPeerFlowProbe
    {
        internal int Id => id;
        internal readonly ManualTimeProvider Clock = new();
        internal readonly TaskCompletionSource Started = Signal();
        internal readonly TaskCompletionSource Exited = Signal();
        internal readonly TaskCompletionSource AllowRight = Signal();
        internal readonly TaskCompletionSource RightEof = Signal();
        internal readonly TaskCompletionSource ThirdOffered = Signal();
        internal readonly TaskCompletionSource<int> Notified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource AllowNoticeExit = Signal();
        internal readonly TaskCompletionSource NoticeDone = Signal();
        internal readonly TaskCompletionSource<int> Posted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Posts;

        public ValueTask PostAsync(int value, CancellationToken ct, SharpLinkParentDeadline deadline = default)
        {
            Interlocked.Increment(ref Posts);
            Posted.TrySetResult(value);
            return default;
        }

        public ValueTask<int> PingAsync(CancellationToken ct) => ValueTask.FromResult(id);

        public async ValueTask<int> UploadAsync(bool hold, IAsyncEnumerable<int> values,
            CancellationToken ct, SharpLinkParentDeadline deadline = default)
        {
            if (hold)
            {
                Started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { Exited.TrySetResult(); }
            }
            return id + await ReadAsync(values, 0, ct);
        }

        public async ValueTask<int> NamedAsync(bool hold, IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
            CancellationToken ct, SharpLinkParentDeadline deadline = default)
        {
            if (hold)
            {
                Started.TrySetResult();
                try
                {
                    await AllowRight.Task.WaitAsync(ct);
                    Require(await ReadAsync(right, 10, ct) == 46);
                    RightEof.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally { Exited.TrySetResult(); }
            }
            return id + await ReadAsync(left, 0, ct) + await ReadAsync(right, 10, ct);
        }

        public async IAsyncEnumerable<int> DuplexAsync(bool hold, IAsyncEnumerable<int> values,
            [EnumeratorCancellation] CancellationToken ct, SharpLinkParentDeadline deadline = default)
        {
            if (hold)
            {
                Started.TrySetResult();
                try
                {
                    yield return id;
                    yield return id + 1;
                    ThirdOffered.TrySetResult();
                    yield return id + 2;
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally { Exited.TrySetResult(); }
            }
            await foreach (var item in values.WithCancellation(ct))
                yield return id + item;
        }

        public async ValueTask NotifyAsync(bool hold, IAsyncEnumerable<int> values,
            CancellationToken ct, SharpLinkParentDeadline deadline = default)
        {
            var result = await UploadAsync(hold, values, ct);
            Notified.TrySetResult(result);
            await AllowNoticeExit.Task.WaitAsync(ct);
            NoticeDone.TrySetResult();
        }

        private static async Task<int> ReadAsync(IAsyncEnumerable<int> values, int first, CancellationToken ct)
        {
            var count = 0;
            var total = 0;
            await foreach (var value in values.WithCancellation(ct))
            {
                Require(value == first + count++);
                total += value;
            }
            Require(count == 4);
            return total;
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Require(bool condition, [CallerArgumentExpression(nameof(condition))] string? message = null)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

[RpcContract]
public interface IPeerFlowProbe : IService
{
    ValueTask<int> PingAsync(CancellationToken ct);
    ValueTask<int> UploadAsync(bool hold, IAsyncEnumerable<int> values, CancellationToken ct,
        SharpLinkParentDeadline deadline = default);
    ValueTask<int> NamedAsync(bool hold, IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        CancellationToken ct, SharpLinkParentDeadline deadline = default);
    IAsyncEnumerable<int> DuplexAsync(bool hold, IAsyncEnumerable<int> values, CancellationToken ct,
        SharpLinkParentDeadline deadline = default);
    [Oneway]
    ValueTask PostAsync(int value, CancellationToken ct, SharpLinkParentDeadline deadline = default);
    [Oneway]
    ValueTask NotifyAsync(bool hold, IAsyncEnumerable<int> values, CancellationToken ct,
        SharpLinkParentDeadline deadline = default);
}
