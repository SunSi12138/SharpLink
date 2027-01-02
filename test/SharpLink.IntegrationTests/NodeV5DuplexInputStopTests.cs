using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("eof")]
    [Arguments("paused")]
    [Arguments("dispose")]
    public async Task DuplexTerminalStopsInputHooksBeforeReenteringTheOutputWrapper(string terminal)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource();
        using var releaseUpload = new ManualResetEventSlim();
        using var releaseHook = new ManualResetEventSlim();
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new MessageSourceProbe(static _ => { }, throwOnDispose: false);
        var terminals = 0;
        await node.ReplaceInterceptorsAsync([
            SharpLinkInterceptorRegistration.RequestMessages<int>((item, context) =>
            {
                var token = context.CancellationToken;
                // This registration runs before any earlier forwarding
                // registration on the same upload token.
                source.Token.Register(() =>
                {
                    blocked.TrySetResult();
                    releaseUpload.Wait(ct);
                });
                entered.TrySetResult(token);
                if (WaitHandle.WaitAny([token.WaitHandle, releaseHook.WaitHandle, ct.WaitHandle]) == 0)
                    stopped.TrySetResult();
                releaseHook.Wait(ct);
                return item;
            }),
            SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(async (value, _, next) =>
                Wrap(await next.InvokeAsync(value)))
        ], outbound: true);

        async IAsyncEnumerable<int> Wrap(IAsyncEnumerable<int> output, [EnumeratorCancellation] CancellationToken token = default)
        {
            await using var inner = output.GetAsyncEnumerator(token);
            if (terminal != "eof")
            {
                Check(await inner.MoveNextAsync() && inner.Current == 42, "Lost the duplex prefix.");
                if (terminal == "paused") yield return inner.Current;
            }
            if (terminal == "dispose") await inner.DisposeAsync();
            else Check(!await inner.MoveNextAsync(), "The remote end yielded an extra item.");

            // A wrapper may join the input before it returns its own EOF.
            // Outer budget disposal cannot be responsible for this signal.
            var input = await entered.Task.WaitAsync(ct);
            Check(source.Token.IsCancellationRequested && input.IsCancellationRequested && !token.IsCancellationRequested,
                "The inner duplex terminal returned before publishing input cancellation.");
            await stopped.Task.WaitAsync(ct);
            Interlocked.Increment(ref terminals);
        }

        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.GetProxy<ITypedShapeProbe>();
        await using var reader = proxy.DuplexAsync(1, source, caller.Token).GetAsyncEnumerator(caller.Token);
        var move = reader.MoveNextAsync().AsTask();
        ChangeReceipt receipt;
        try
        {
            await wire.GrantAsync(0, 1, node.ResolveContract(typeof(ITypedShapeProbe)).Contract, 0x1000001);
            await wire.ReadAsync(4, 0, 1);
            (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
            await wire.WriteAsync(9, 0, 1, [1, 0]);
            var input = await entered.Task.WaitAsync(ct);
            Check(!input.IsCancellationRequested, "The input was stopped before any terminal.");
            if (terminal != "eof") await wire.WriteAsync(7, 0, 1, [0, 0, .. I32(42)]);
            if (terminal == "paused")
                Check(await move.WaitAsync(ct) && reader.Current == 42, "The wrapper lost the first output item.");
            if (terminal != "dispose")
            {
                await wire.WriteAsync(8, 0, 1, [0, 0]);
                await wire.WriteAsync(5, 0, 1, new byte[8]);
            }
            if (terminal == "paused")
            {
                // The response has been processed, with no pending pull
                // or consumer disposal to rescue a lost notification.
                await wire.WriteAsync(14, 1, 1, [42]);
                (await wire.ReadAsync(15, 1, 1)).End([42]);
                Check(input.IsCancellationRequested, "The paused wrapper delayed input cancellation.");
                move = reader.MoveNextAsync().AsTask();
            }
            Check(!await move.WaitAsync(ct) && terminals == 1, "The output wrapper missed its terminal.");
            await blocked.Task.WaitAsync(ct);
            receipt = await node.ReplaceInterceptorsAsync([], outbound: true);
            CheckInterceptorStream(receipt);
            Check(!caller.IsCancellationRequested && source.Disposals == 0 && peer.IsActive,
                "The duplex terminal cancelled the caller or released a held producer.");
        }
        finally
        {
            releaseHook.Set();
            releaseUpload.Set();
            if (!move.IsCompleted) await CancelFailedInterceptorCallAsync(move, caller, ct);
            peer.Abort();
        }
        await receipt.Retirement.WaitAsync(ct);
        CheckSingleRelease(receipt);
        Check(source.Disposals == 1 && source.Reads == 1, "The late input hook leaked or repeated a read.");
    }
}
