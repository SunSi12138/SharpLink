using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("reply")]
    [Arguments("blocked-upload")]
    [Arguments("stop")]
    [Arguments("abandon")]
    public async Task EarlyOutputCompletionStopsPendingInputHooksAndRetainsTheirCallbacks(string terminal)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        using var releaseUpload = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken input = default;
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = 0;
        var responses = 0;
        var source = new MessageSourceProbe(static _ => { }, throwOnDispose: false);
        await node.ReplaceInterceptorsAsync([
            SharpLinkInterceptorRegistration.RequestMessages<int>((item, context) =>
            {
                var token = context.CancellationToken;
                if (terminal == "blocked-upload")
                {
                    input = token;
                    // A later registration on the wire upload token runs
                    // before its callbacks can forward cancellation.
                    source.Token.Register(() =>
                    {
                        blocked.TrySetResult();
                        releaseUpload.Wait(ct);
                    });
                }
                token.Register(() =>
                {
                    callback.TrySetResult();
                    releaseCallback.Wait(ct);
                    Interlocked.Increment(ref callbacks);
                });
                entered.TrySetResult(token);
                // Only the message context can make normal progress. The two
                // other handles let a failed assertion unwind the producer.
                if (WaitHandle.WaitAny([token.WaitHandle, resume.WaitHandle, ct.WaitHandle]) == 0)
                    cancelled.TrySetResult();
                resume.Wait(ct);
                return item;
            }),
            SharpLinkInterceptorRegistration.Response<int>((value, context) =>
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (terminal == "blocked-upload")
                    Check(input.IsCancellationRequested, "The response stage would wait for a blocked upload callback.");
                Interlocked.Increment(ref responses);
                return value;
            })
        ], outbound: true);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        await using var reader = terminal == "abandon" ? proxy.Map(source, caller.Token).GetAsyncEnumerator(caller.Token) : null;
        var result = reader == null ? proxy.Sum(source, AsyncEnumerable.Empty<int>(), caller.Token).AsTask() : null;
        var first = reader?.MoveNextAsync().AsTask();
        ChangeReceipt receipt;
        try
        {
            await wire.GrantAsync(0, 1, node.ResolveContract(typeof(INodeV5Counter)).Contract, 0x1000001);
            await wire.ReadAsync(4, 0, 1);
            if (reader != null) (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
            await wire.WriteAsync(9, 0, 1, [1, 0]);
            var token = await entered.Task.WaitAsync(ct);
            Check(!token.IsCancellationRequested, "The upload was cancelled before its result.");
            if (reader == null)
            {
                await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
                Check(await result!.WaitAsync(ct) == 42 && responses == 1, "The pending hook changed the early result.");
                if (terminal == "blocked-upload") await blocked.Task.WaitAsync(ct);
                releaseUpload.Set();
            }
            else
            {
                await wire.WriteAsync(7, 0, 1, [0, 0, .. I32(42)]);
                Check(await first!.WaitAsync(ct) && reader.Current == 42, "The pending hook blocked duplex progress.");
                await reader.DisposeAsync().AsTask().WaitAsync(ct);
            }

            receipt = await node.ReplaceInterceptorsAsync([], outbound: true);
            CheckInterceptorStream(receipt);
            if (terminal == "stop") await node.StopAsync(TimeSpan.Zero, ct);
            else Check(!await receipt.Retirement.DrainAsync(TimeSpan.Zero, ct), "A held hook was reported released.");
            Check(token.IsCancellationRequested && !caller.IsCancellationRequested, "The late input hook lost its signal.");
            await cancelled.Task.WaitAsync(ct);
            await callback.Task.WaitAsync(ct);
            CheckInterceptorStream(receipt);
            resume.Set();
            while (receipt.Retirement.RemainingCalls != 0) await Task.Delay(1, ct);
            Check(!receipt.Retirement.WhenReleased.IsCompleted && source.Disposals == 1 && callbacks == 0,
                "The pipeline lost a live cancellation callback or failed to dispose its input.");
        }
        finally
        {
            resume.Set();
            releaseUpload.Set();
            releaseCallback.Set();
            peer.Abort();
            if (first is { IsCompleted: false }) await CancelFailedInterceptorCallAsync(first, caller, ct);
        }
        await receipt.Retirement.WaitAsync(ct);
        CheckSingleRelease(receipt);
        Check(callbacks == 1 && source.Disposals == 1 && source.Reads == 1 && !caller.IsCancellationRequested,
            "A late callback changed the caller or repeated upload cleanup.");
    }
}
