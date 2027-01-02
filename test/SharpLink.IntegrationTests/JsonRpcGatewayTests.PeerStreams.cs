using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface IJsonTimedStream : IService
{
    [Sdk.Timeout(0.2)]
    IAsyncEnumerable<int> ReadAsync(CancellationToken cancellationToken);
}

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task PeerOutputStreamClaimsOneEnumeratorBeforeStartingTheCallback()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonGateway>(facts => facts.HasScope("read"));
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var callback = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "single-use", identity, send: (message, _) =>
        {
            callback.SetResult(Parse(message));
            return default;
        });

        await session.RunAsync(DriveAsync, guard.Token);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(session, token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonGateway>();
            var unused = proxy.RangeAsync(1, token);
            await using (var reader = unused.GetAsyncEnumerator(token))
                await RejectSecondAsync(unused, token);
            await RejectSecondAsync(unused, token);

            var stream = proxy.RangeAsync(1, token);
            await using (var reader = stream.GetAsyncEnumerator(token))
            {
                await RejectSecondAsync(stream, token);
                if (reader is IAsyncEnumerable<int> alias)
                    await RejectSecondAsync(alias, token);
                Check(!callback.Task.IsCompleted);
                var first = reader.MoveNextAsync().AsTask();
                var request = await callback.Task.WaitAsync(token);
                Check(request.GetProperty("method").ValueEquals("IJsonGateway.RangeAsync"));
                var output = ReadReverseOutput(request);
                var batch = "[" + output.Accepted + "," + output.Item(0, "42") + ","
                    + output.Complete(1) + "," + output.Result(1) + "]";
                Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(batch), token) is null);
                Check(await first.WaitAsync(token) && reader.Current == 42);
                Check(!await reader.MoveNextAsync().AsTask().WaitAsync(token));
            }
            await RejectSecondAsync(stream, token);
            return null;
        }

        static async Task RejectSecondAsync(IAsyncEnumerable<int> stream, CancellationToken token)
        {
            IAsyncEnumerator<int> duplicate;
            try { duplicate = stream.GetAsyncEnumerator(token); }
            catch (InvalidOperationException) { return; }
            await duplicate.DisposeAsync();
            throw new InvalidOperationException("A second GetAsyncEnumerator must fail synchronously.");
        }
    }

    [Test]
    public async Task PeerOutputStreamMethodTimeoutStartsBeforeEnumeratorAcquisition()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonTimedStream>(facts => facts.HasScope("read"));
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var sends = 0;
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "elapsed", identity, send: (_, _) =>
        {
            Interlocked.Increment(ref sends);
            return default;
        });

        await session.RunAsync(DriveAsync, guard.Token);
        Check(sends == 0);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(session, token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonTimedStream>();
            var stream = proxy.ReadAsync(token);
            // Sample after creating the call. Once this later deadline has elapsed,
            // even an immediate first move must fail without sending a callback.
            var clock = TimeProvider.System;
            var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(0.2), clock);
            while (!deadline.IsExpired(clock))
                await Task.Delay(deadline.GetRemaining(clock) + TimeSpan.FromMilliseconds(1), token);
            await using var reader = stream.GetAsyncEnumerator(token);
            await PeerFailureAsync(reader.MoveNextAsync().AsTask(), SharpLinkErrorCode.DeadlineExceeded, token);
            return null;
        }
    }
}
