namespace SharpLink.IntegrationTests;

public sealed class PeerReentryTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FullInboundSlotsStillAllowRepliesCreditAndHealthChecks(bool perConnection)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new Endpoint(100);
        var worker = new Endpoint(200);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseRuntime(Limits).UsePeerDeadlinePropagation()
            .UseHeartbeat(TimeSpan.FromMilliseconds(25), TimeSpan.FromSeconds(10))
            .AddService<IPeerReentry>(hub)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        if (!perConnection)
            listener.UseAdmissionControl(options => options.Global.UseConcurrency(4));
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);

        var dialer = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRuntime(Limits).UsePeerDeadlinePropagation().UseRequestTimeout()
            .UseHeartbeat(TimeSpan.FromMilliseconds(25), TimeSpan.FromSeconds(10))
            .AddService<IPeerReentry>(worker);
        if (!perConnection)
            dialer.UsePeerAdmissionControl(options => options.Global.UseConcurrency(4));
        await using var client = dialer.Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var reverse = hub.Other = peer.GetProxy<IPeerReentry>();
        var forward = worker.Other = client.GetProxy<IPeerReentry>();
        var reason = perConnection
            ? SharpLinkErrorDetails.ResourceExhausted.PerConnectionCallCapacity
            : SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency;

        await CheckBothDirectionsAsync();
        for (var turn = 0; turn < 10; turn++)
        {
            var round = hub.Round = worker.Round = new Round(reason);
            var jobs = new List<Task>();
            for (var i = 0; i < 3; i++)
            {
                jobs.Add(CheckSaturatedAsync(forward, i, 100, ct));
                jobs.Add(CheckSaturatedAsync(reverse, i, 200, ct));
            }
            jobs.Add(ReadBlocksAsync(forward, 100, round, ct));
            jobs.Add(ReadBlocksAsync(reverse, 200, round, ct));
            jobs.Add(CheckControlAsync(round, client, ct));
            await Task.WhenAll(jobs).WaitAsync(ct);
            if (peer.State != PeerSessionState.Active || server.Peers.ActiveSessionCount != 1)
                throw new InvalidOperationException("The original peer was lost during reentry.");
            await CheckBothDirectionsAsync();
        }

        var forwardClient = (SharpLinkClient)client;
        while (((SharpLinkServer)server).ActiveCallCountForDiagnostics != 0 ||
               forwardClient.PendingCallCount != 0 || forwardClient.ActiveClientCallCount != 0 ||
               forwardClient.ActiveClientStreamCount != 0)
            await Task.Delay(1, ct);
        await server.StopAsync(TimeSpan.FromSeconds(5), ct);

        void Limits(SharpLinkRuntimeOptions options)
        {
            if (perConnection)
                options.FlowControl.MaxConcurrentCallsPerConnection = 4;
            options.FlowControl.MaxSendQueueBytes = 64 * 1024;
            options.FlowControl.StreamReceiveWindowBytes = 8 * 1024;
            options.FlowControl.ConnectionReceiveWindowBytes = 16 * 1024;
        }

        async Task CheckBothDirectionsAsync()
        {
            // Exercise successful nested calls before and after each overload.
            var a = forward.BounceAsync(1, false, ct).AsTask();
            var b = reverse.BounceAsync(2, false, ct).AsTask();
            await Task.WhenAll(a, b).WaitAsync(ct);
            if (await a != 201 || await b != 102)
                throw new InvalidOperationException("A callback was dispatched to the wrong RPC role.");
        }
    }

    [Test]
    public async Task IdentityPartitionLimitsParallelSessionsWithoutBlockingOtherPeersOrResponses()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new ConnectionBehaviorService
        {
            SlowUnaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueSlowUnary = release.Task
        };
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(hub).EnablePeerRpc().RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (request, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(
                    new SharpLinkAuthenticationContext(request.Payload.Span[0] == 1 ? "first" : "second")))))
            .UseAdmissionControl(rules => rules.UsePartition(
                call => call.AuthenticationContext?.Subject, partition => partition.UseConcurrency(1)));
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);

        ISharpLinkClient Connect(byte id) => SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { id }))).Build();

        await using var first = Connect(1);
        await using var parallel = Connect(1);
        await using var other = Connect(2);
        await first.ConnectAsync(ct);
        await parallel.ConnectAsync(ct);
        await other.ConnectAsync(ct);
        while (server.Peers.ActiveSessionCount != 3)
            await Task.Delay(1, ct);
        var sessions = server.Peers.GetSessions("first");
        if (sessions.Count != 2 || server.Peers.ActivePeerCount != 2)
            throw new InvalidOperationException("The two physical connections must share their identity.");

        var held = first.GetProxy<IConnectionBehaviorService>().SlowAsync(10, ct).AsTask();
        try
        {
            await hub.SlowUnaryStarted!.Task.WaitAsync(ct);
            try
            {
                await parallel.GetProxy<IConnectionBehaviorService>().PingAsync(1).AsTask().WaitAsync(ct);
                throw new InvalidOperationException("A second connection bypassed the identity partition.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted &&
                error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency)
            { }
            if (await other.GetProxy<IConnectionBehaviorService>().PingAsync(1) != 2)
                throw new InvalidOperationException("The other identity was blocked.");
            foreach (var session in sessions)
                if (await session.GetProxy<IConnectionBehaviorService>().PingAsync(2) != 3)
                    throw new InvalidOperationException("Forward admission intercepted a callback response.");
        }
        finally { release.TrySetResult(); }
        if (await held.WaitAsync(ct) != 10)
            throw new InvalidOperationException("The original request lost its slot.");
    }

    private static async Task CheckSaturatedAsync(
        IPeerReentry target, int index, int endpoint, CancellationToken ct)
    {
        if (await target.BounceAsync(index, true, ct) != endpoint + index)
            throw new InvalidOperationException("A saturated Unary received another call's reply.");
    }

    private static async Task CheckControlAsync(Round round, ISharpLinkClient client, CancellationToken ct)
    {
        await round.BothReading.Task.WaitAsync(ct);
        try
        {
            for (var i = 0; i < 10; i++)
            {
                if ((await client.CheckHealthAsync(ct)).Outcome != SharpLinkHealthProbeOutcome.Success)
                    throw new InvalidOperationException("Health traffic stalled behind business admission.");
            }
        }
        finally { round.Probed.TrySetResult(); }
    }

    private static async Task ReadBlocksAsync(
        IPeerReentry target, int endpoint, Round round, CancellationToken ct)
    {
        var count = 0;
        await foreach (var block in target.BlocksAsync(ct))
        {
            if (block.Length != 2048 || block[0] != endpoint || block[^1] != count++)
                throw new InvalidOperationException("Wrong stream, payload size or ordering.");
            // Hold back credit on both 64 KiB streams while waiting for the
            // nested replies. Neither reader may block behind that flow control.
            if (count == 1)
            {
                round.StartReading();
                await round.Rejected.Task.WaitAsync(ct);
            }
        }
        if (count != 32)
            throw new InvalidOperationException($"Expected 32 blocks, received {count}.");
    }

    private sealed class Round(ushort expectedDetail)
    {
        internal readonly TaskCompletionSource Full = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource BothReading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Rejected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Probed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;
        private int _completed;
        private int _reading;

        internal void StartReading()
        {
            if (Interlocked.Increment(ref _reading) == 2)
                BothReading.TrySetResult();
        }

        internal async Task ReenterAsync(IPeerReentry target, CancellationToken ct)
        {
            // Three Unary handlers and one stream occupy all four slots on
            // each side. Each handler now fans out four calls, 16 per direction.
            if (Interlocked.Increment(ref _entered) == 8)
                Full.TrySetResult();
            await BothReading.Task.WaitAsync(ct);
            try
            {
                await Task.WhenAll(Enumerable.Range(0, 4).Select(i => RejectAsync(target, i, ct)));
                if (Interlocked.Increment(ref _completed) == 8)
                    Rejected.TrySetResult();
            }
            catch (Exception error)
            {
                Rejected.TrySetException(error);
                throw;
            }
            // Keep all permits until every nested response has arrived.
            await Rejected.Task.WaitAsync(ct);
            await Probed.Task.WaitAsync(ct);
        }

        private async Task RejectAsync(IPeerReentry target, int index, CancellationToken ct)
        {
            try
            {
                _ = await target.EchoAsync(index, ct);
                throw new InvalidOperationException("An extra request bypassed the configured inbound limit.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted &&
                                                  error.DetailCode == expectedDetail)
            { }
        }
    }

    private sealed class Endpoint(byte id) : IPeerReentry
    {
        internal IPeerReentry Other = null!;
        internal Round Round = null!;

        public ValueTask<int> EchoAsync(int value, CancellationToken ct) => ValueTask.FromResult(id + value);

        public async ValueTask<int> BounceAsync(int value, bool saturate, CancellationToken ct)
        {
            if (!saturate)
                return await Other.EchoAsync(value, ct);
            await Round.ReenterAsync(Other, ct);
            return id + value;
        }

        public async IAsyncEnumerable<byte[]> BlocksAsync([EnumeratorCancellation] CancellationToken ct)
        {
            var calls = Round.ReenterAsync(Other, ct);
            await Round.Full.Task.WaitAsync(ct);
            for (byte index = 0; index < 32; index++)
            {
                var block = new byte[2048];
                block[0] = id;
                block[^1] = index;
                yield return block;
            }
            await calls;
        }
    }
}

[RpcContract]
public interface IPeerReentry : IService
{
    ValueTask<int> EchoAsync(int value, CancellationToken ct);
    ValueTask<int> BounceAsync(int value, bool saturate, CancellationToken ct);
    IAsyncEnumerable<byte[]> BlocksAsync(CancellationToken ct);
}
