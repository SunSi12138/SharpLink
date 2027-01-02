using System.Text;
using System.Text.Json;
using PeerRpc;
using SharpLink.Interop.JsonRpc;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    private const string ParentRequest = """
        {"jsonrpc":"2.0","id":1,"method":"IHub.ReportAsync","_meta":{"timeoutMs":5000}}
        """;

    private sealed class DeadlineProbe : IHub, ISensor
    {
        internal SharpLinkCallContextValue Last;
        internal int Calls;

        public ValueTask<string> ReportAsync(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
        {
            Last = call;
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult("ok");
        }

        public async IAsyncEnumerable<int> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken,
            SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default)
        {
            await ReportAsync(cancellationToken, call);
            yield return 42;
        }
    }

    private static async Task ReportAsync(JsonRpcBridgeDispatcher.Session session, CancellationToken token)
    {
        var reply = await session.DispatchAsync(Encoding.UTF8.GetBytes(ParentRequest), token);
        Check(Parse(reply!).GetProperty("result").ValueEquals("ok"));
    }

    [Test]
    public async Task JsonServiceParentRestrictsPreparedNativeCallsButForwardingHasItsOwnGrant()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-json-parent-" + Guid.NewGuid().ToString("N");
        var remote = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(remote)));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        var upstream = new DeadlineProbe();
        await using var sensor = await server.CreateServiceAsync<ISensor>(upstream, Expose.On("api"), ct);
        await using var hub = await server.CreateServiceAsync<IHub>(upstream, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("peer", pipe).Authenticate("peer", verifier)
            .Gateway("json").AllowAnonymous("json").Build();
        var local = new DeadlineProbe();
        await using var registration = await client.CreateServiceAsync<IHub>(local, Expose.On("json"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("peer", ct);
        var proxy = peer.CreateProxy<ISensor>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);

        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService(registration, "json");
        var other = new SharpLinkAuthenticationContext("device", "elsewhere", ["read"]);
        await ReportAsync(new(gateway, "in", other), ct);
        Check(local.Calls == 1);
        await using (var denied = proxy.Service.ReadAsync(ct, local.Last.ParentDeadline).GetAsyncEnumerator(ct))
            await PeerFailureAsync(denied.MoveNextAsync().AsTask(), SharpLinkErrorCode.AuthorizationDenied, ct);
        Check(upstream.Calls == 0);
        await ReadAsync(default);
        await ReportAsync(new(gateway, "equivalent", new("device", "fleet", ["read"])), ct);
        await ReadAsync(local.Last.ParentDeadline);
        Check((await CallAsync(gateway, ParentRequest)).GetProperty("result").ValueEquals("ok"));
        await ReadAsync(local.Last.ParentDeadline);
        Check(upstream.Calls == 3);

        var forward = peer.CreateProxy<IHub>();
        await forward.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        await using var forwarding = new JsonRpcBridgeDispatcher();
        forwarding.RegisterProxy(forward);
        await ReportAsync(new(forwarding, "forward", other), ct);
        Check(upstream.Calls == 4 && upstream.Last.Authentication is null);
        CheckBudget();

        async Task ReadAsync(SharpLinkParentDeadline parent)
        {
            await using var stream = proxy.Service.ReadAsync(ct, parent).GetAsyncEnumerator(ct);
            Check(await stream.MoveNextAsync() && stream.Current == 42 && !await stream.MoveNextAsync());
            if (parent.Deadline.HasValue) CheckBudget();
        }

        void CheckBudget()
        {
            var remaining = upstream.Last.Deadline.GetRemaining(upstream.Last.Clock!);
            Check(remaining > TimeSpan.Zero && remaining <= TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task JsonServiceParentPermitsOnlySameOrEquivalentJsonPeers()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = PeerGateway();
        var local = new DeadlineProbe();
        gateway.RegisterService<IHub>(local);
        gateway.RegisterPeerContract<ISensor>(facts => facts.HasScope("read"));
        var frames = new List<JsonElement>();
        var target = new JsonRpcBridgeDispatcher.Session(gateway, "target", new("device", "fleet", ["read"]),
            send: (message, _) => { frames.Add(Parse(message)); return ValueTask.CompletedTask; });
        await target.RunAsync(DriveAsync, guard.Token);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(target, token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<ISensor>();
            // Trust for schema access alone cannot authorize a different tenant.
            await ReportAsync(new(gateway, "other", new("device", "other", ["read"]), trusted: true), token);
            await using (var denied = proxy.ReadAsync(token, local.Last.ParentDeadline).GetAsyncEnumerator(token))
            {
                var first = denied.MoveNextAsync().AsTask();
                Check(frames.Count == 0);
                await PeerFailureAsync(first, SharpLinkErrorCode.AuthorizationDenied, token);
            }
            await VerifyAsync(default);
            await ReportAsync(target, token);
            await VerifyAsync(local.Last.ParentDeadline);
            await ReportAsync(new(gateway, "sibling", new("device", "fleet", ["read"])), token);
            await VerifyAsync(local.Last.ParentDeadline);
            return null;

            async Task VerifyAsync(SharpLinkParentDeadline parent)
            {
                await using var reader = proxy.ReadAsync(token, parent).GetAsyncEnumerator(token);
                var first = reader.MoveNextAsync().AsTask();
                var request = frames.Single();
                if (parent.Deadline.HasValue)
                    Check(request.GetProperty("_meta").GetProperty("timeoutMs").GetInt32() is > 0 and <= 5000);
                await FinishEmptyAsync(target, request, first, token);
                frames.Clear();
            }
        }
    }

    [Test]
    [Arguments("identity")]
    [Arguments("deadline")]
    [Arguments("reduced")]
    public Task QueuedCallbackRechecksParentBeforePublishingAnyStream(string scenario)
        => CheckQueuedParentAsync(scenario, "direct");

    [Test]
    [Arguments("deadline", "system")]
    [Arguments("reduced", "native")]
    [Arguments("deadline", "cutoff")]
    public Task QueuedCallbackRechecksSavedInterceptorParent(string scenario, string projection)
        => CheckQueuedParentAsync(scenario, projection);

    private static async Task CheckQueuedParentAsync(string scenario, string projection)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = PeerGateway(capacity: 1);
        gateway.RegisterPeerContract<ISensor>(facts => facts.HasScope("read"));
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "writer", new("device", "fleet", ["read"]),
            send: (message, token) =>
            {
                if (Interlocked.Increment(ref writes) == 1) return new ValueTask(resume.Task.WaitAsync(token));
                request.TrySetResult(Parse(message));
                return ValueTask.CompletedTask;
            });
        await session.RunAsync(DriveAsync, guard.Token);
        Check(writes == 2 && gateway.Peers.ActiveSessionCount == 0);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(session, token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<ISensor>();
            var clock = new ManualTimeProvider();
            var source = new SharpLinkAuthenticationContext("device", "fleet", ["read"],
                expiresAt: scenario == "identity" ? clock.GetUtcNow().AddSeconds(1) : null);
            var parent = new SharpLinkParentDeadline(RpcDeadline.Create(TimeSpan.FromSeconds(5), clock) with
            {
                Origin = new(source, clock)
            }, clock);
            var intermediate = new ManualTimeProvider();
            if (projection != "direct")
                parent = await CaptureNativeParentAsync(parent, projection == "system" ? TimeProvider.System : intermediate,
                    projection == "cutoff" ? clock : null, token);
            await using var reader = proxy.ReadAsync(token, parent).GetAsyncEnumerator(token);
            var samples = clock.TimestampReadCount;
            var blocked = session.SendAsync("{}"u8.ToArray(), token).AsTask();
            Task<bool> first;
            bool sampledBeforeQueue;
            try
            {
                first = reader.MoveNextAsync().AsTask();
                Check(writes == 1 && !blocked.IsCompleted && !first.IsCompleted);
                sampledBeforeQueue = clock.TimestampReadCount > samples;
                // The saved context says five seconds. Selection tightened it to two.
                // Only the intermediate clock spends those two while the writer waits.
                if (projection == "cutoff") intermediate.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(2));
                else clock.Advance(TimeSpan.FromSeconds(scenario == "identity" ? 1 : scenario == "deadline" ? 5 : 3));
            }
            finally { resume.TrySetResult(); }
            await blocked.WaitAsync(token);
            var winner = await Task.WhenAny(first, request.Task).WaitAsync(token);
            if (scenario == "reduced")
            {
                Check(winner == request.Task);
                var frame = await request.Task;
                Check(frame.GetProperty("_meta").GetProperty("timeoutMs").GetInt32() is > 0 and <= 2000);
                await FinishEmptyAsync(session, frame, first, token);
            }
            else
            {
                Check(winner == first && writes == 1 && !request.Task.IsCompleted);
                await PeerFailureAsync(first, scenario == "identity" ? SharpLinkErrorCode.AuthenticationExpired
                    : SharpLinkErrorCode.DeadlineExceeded, token);
                // Both pending callback and stream limits are one. A fresh call
                // can use both immediately, with the first unpublished stream ID.
                await using var fresh = proxy.ReadAsync(token).GetAsyncEnumerator(token);
                var next = fresh.MoveNextAsync().AsTask();
                var frame = await request.Task.WaitAsync(token);
                Check(ReadReverseOutput(frame).Call == "l:1");
                await FinishEmptyAsync(session, frame, next, token);
            }
            Check(sampledBeforeQueue);
            return null;
        }
    }

    private static async Task<SharpLinkParentDeadline> CaptureNativeParentAsync(SharpLinkParentDeadline parent,
        TimeProvider local, ManualTimeProvider? advanceBeforeSelection, CancellationToken token)
    {
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(local)).Build();
        SharpLinkParentDeadline saved = default;
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>((value, context, next) =>
        {
            saved = context.Call.ParentDeadline;
            if (advanceBeforeSelection is null) return new(value);
            advanceBeforeSelection.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(3));
            return next.InvokeAsync(value);
        })], outbound: true);
        await node.StartAsync(token);
        // No session is needed. Selecting from an empty pool refreshes the cutoff
        // after the interceptor saved its context, then reports Unavailable.
        var channel = new PeerChannel(node, static () => [], new(1, default, []), null);
        var method = new RpcMethodDescriptor(1, 1, RpcMethodKind.Unary, true, false, false, null);
        var codec = channel.RuntimeContext.Codecs.GetCodec<int>();
        var call = channel.InvokeUnaryAsync(method, 42, codec, codec, null, token, parent);
        if (advanceBeforeSelection is null) Check(await call == 42);
        else await PeerFailureAsync(call.AsTask(), SharpLinkErrorCode.Unavailable, token);
        Check(saved.Deadline.HasValue && ReferenceEquals(saved.Clock, local));
        return saved;
    }

    private static async Task FinishEmptyAsync(JsonRpcBridgeDispatcher.Session session, JsonElement frame,
        Task<bool> first, CancellationToken token)
    {
        var output = ReadReverseOutput(frame);
        Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Accepted), token) is null);
        Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Finish(0)), token) is null);
        Check(!await first.WaitAsync(token));
    }
}
