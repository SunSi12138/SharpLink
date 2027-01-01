namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface INodeV5SessionProbe : IService
{
    ValueTask<int> UploadAsync(IAsyncEnumerable<byte[]> chunks, CancellationToken token);
    ValueTask<int> ProbeAsync(int value, CancellationToken token);
}

public sealed partial class NodeV5Tests
{
    private sealed class SessionProbe : INodeV5SessionProbe
    {
        internal INodeV5SessionProbe Callback = null!;
        internal Func<int, CancellationToken, ValueTask<int>>? Nested;
        internal int Probes;

        public ValueTask<int> ProbeAsync(int value, CancellationToken token)
        {
            Interlocked.Increment(ref Probes);
            return Nested?.Invoke(value, token) ?? ValueTask.FromResult(value + 1);
        }

        public async ValueTask<int> UploadAsync(IAsyncEnumerable<byte[]> chunks, CancellationToken token)
        {
            await using var input = chunks.GetAsyncEnumerator(token);
            Check(await input.MoveNextAsync(), "Missing first upload chunk.");
            int bytes = input.Current.Length;
            var callback = Callback.ProbeAsync(41, token).AsTask();
            while (await input.MoveNextAsync()) bytes += input.Current.Length;
            return bytes + await callback;
        }
    }

    [Test]
    public async Task SingleBusinessPermitKeepsBothCatalogsLiveDuringUploadAndRejectsRecursiveCallback()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        const int window = 512 * 1024;
        var pipe = "n5-recursion-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .AllowAnonymous("api").AllowDiscovery("api")
            .UseLimits(new() { MaxCalls = 1, MaxPayloadBytes = window, ReceiveBytes = window })
            .OnPeerConnected(p => { accepted.TrySetResult(p); return default; }).Build();
        var receiver = new SessionProbe();
        await using var service = await server.CreateServiceAsync<INodeV5SessionProbe>(receiver, Expose.On("api"), ct);

        // The dialer needs two outstanding requests (upload and recursion), but
        // its inbound business quota, like the listener's, is exactly one.
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe)
            .AllowAnonymous("hub").AllowDiscovery("hub").UseLimits(new() { MaxCalls = 2 }).Build();
        var sender = new SessionProbe();
        await using var callback = await client.CreateServiceAsync<INodeV5SessionProbe>(sender, Expose.On("hub"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await client.UpdateAdmissionAsync(new(1, 8, 8, 8), cancellationToken: ct);
        var forward = await client.OpenSessionAsync("hub", ct);
        var reverse = await accepted.Task.WaitAsync(ct);
        var proxy = forward.GetProxy<INodeV5SessionProbe>();
        receiver.Callback = reverse.GetProxy<INodeV5SessionProbe>();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdPull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejected = new TaskCompletionSource<SharpLinkException?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.Nested = async (value, token) =>
        {
            entered.TrySetResult();
            await thirdPull.Task.WaitAsync(token);
            try
            {
                await proxy.ProbeAsync(value, token);
                rejected.TrySetResult(null);
            }
            catch (SharpLinkException error) { rejected.TrySetResult(error); }
            await resume.Task.WaitAsync(token);
            return value + 1;
        };

        var chunk = new byte[window - 64];
        async IAsyncEnumerable<byte[]> Upload([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return chunk;
            await entered.Task.WaitAsync(token);
            yield return chunk;
            // With one full-width grant, this pull proves the service consumed
            // a large item while the reverse callback was still executing.
            thirdPull.TrySetResult();
            await resume.Task.WaitAsync(token);
            yield return chunk;
        }

        var upload = proxy.UploadAsync(Upload(ct), ct).AsTask();
        try
        {
            if (await Task.WhenAny(thirdPull.Task, upload).WaitAsync(ct) == upload)
                throw new InvalidOperationException($"Upload returned {await upload} before the third credit.");
            Check(server.Peers.Sessions.Single() == reverse && client.Peers.Sessions.Single() == forward &&
                forward.IsBidirectionalEnabled && reverse.IsBidirectionalEnabled,
                "The upload and callback must share a single bidirectional session.");
            var catalogs = await Task.WhenAll(forward.ListSchemasAsync(ct).AsTask(), reverse.ListSchemasAsync(ct).AsTask())
                .WaitAsync(ct);
            Check(catalogs[0].Single().PublisherEpoch == server.PublisherEpoch &&
                catalogs[1].Single().PublisherEpoch == client.PublisherEpoch, "A catalog reply crossed directions.");
            Check(await rejected.Task.WaitAsync(ct) is
            {
                Code: SharpLinkErrorCode.ResourceExhausted,
                DetailCode: SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency
            },
                "The recursive request did not receive a remote business concurrency refusal.");
            Check(!upload.IsCompleted && reverse.ReservedStreamBytes == window &&
                server.AdmissionSnapshot is { Active: 1, Queued: 0 } && client.AdmissionSnapshot is { Active: 1, Queued: 0 } &&
                server.AdmissionRejections.Node == 1 && client.AdmissionRejections == default &&
                receiver.Probes == 0 && sender.Probes == 1, "Recursion bypassed admission or displaced an active call.");
        }
        finally { resume.TrySetResult(); }

        Check(await upload.WaitAsync(ct) == 3 * chunk.Length + 42, "The upload or its callback was lost.");
        while (server.AdmissionSnapshot.Active != 0 || client.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        Check(server.AdmissionSnapshot == default && client.AdmissionSnapshot == default &&
            reverse.ReservedStreamBytes == 0 && forward.ReservedStreamBytes == 0 &&
            await proxy.ProbeAsync(41, ct) == 42 && receiver.Probes == 1, "The session retained a permit or stream credit.");
    }
}
