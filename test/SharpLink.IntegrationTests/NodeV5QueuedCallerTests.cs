using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource, NotInParallel]
    public async Task CallerCancellationDuringFinalWriterSamplePreventsSubmission(
        [Matrix("empty", "unmatched", "matched")] string chain, [Matrix(false, true)] bool stream)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        using var clock = new PausedSubmissionClock(ct);
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing)))
            .AllowAnonymous("wire").ConfigureRuntime(builder => builder.UseTimeProvider(clock)).Build();
        if (chain == "unmatched")
            await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.RequestMessages<int>(
                static (_, _) => throw new InvalidOperationException("Neither call has a client stream."))], outbound: true);
        if (chain == "matched")
            await node.ReplaceInterceptorsAsync([
                SharpLinkInterceptorRegistration.Around<int, int>((value, _, next) =>
                {
                    var result = next.InvokeAsync(value);
                    queued.TrySetResult();
                    return result;
                }),
                SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
                    async (value, context, next) => Forward(await next.InvokeAsync(value), context))
            ], outbound: true);

        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.CreateProxy<INodeV5Counter>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);

        // Occupy the writer until the prepared call has queued its request.
        // A matching chain opens next on a worker, so wait for that worker too.
        await wire.WriteAsync(14, 1, 1, [41]);
        var first = await outgoing.Reader.ReadAtLeastAsync(17, ct);
        await using var output = stream ? proxy.Service.Count(1, caller.Token).GetAsyncEnumerator() : null;
        Task pending = output == null ? proxy.Service.Add(1, caller.Token).AsTask() : output.MoveNextAsync().AsTask();
        CancellationTokenRegistration registration = default;
        Task cancellation = Task.CompletedTask;
        try
        {
            try
            {
                if (chain == "matched") await queued.Task.WaitAsync(ct);
                clock.Arm();
            }
            finally { outgoing.Reader.AdvanceTo(first.Buffer.End); }
            await clock.Entered.Task.WaitAsync(ct);

            // The writer is inside Prepare's final deadline refresh. Hold
            // propagation on the original caller token, before any framework
            // registration can signal the logical budget or the wire call.
            registration = caller.Token.Register(() =>
            {
                blocked.SetResult();
                release.Wait(ct);
            });
            cancellation = caller.CancelAsync();
            await blocked.Task.WaitAsync(ct);
            Check(caller.IsCancellationRequested && !cancellation.IsCompleted, "Missed the caller cancellation barrier.");
            await wire.WriteAsync(14, 1, 2, [42]);
            clock.Resume();
            // An escaped Request would precede this Pong. The withdrawal must
            // also wake the caller while cancellation callbacks are still held.
            (await wire.ReadAsync(15, 1, 2)).End([42]);
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                error => error.CancellationToken == caller.Token);
            Check(!cancellation.IsCompleted && peer.ReservedStreamBytes == 0, "Withdrawal waited or leaked stream credit.");
        }
        finally
        {
            clock.Resume();
            release.Set();
            await cancellation.WaitAsync(ct);
            registration.Dispose();
            if (!pending.IsCompleted) await CancelFailedInterceptorCallAsync(pending, caller, ct);
        }

        var accepted = proxy.Service.Add(41, ct).AsTask();
        var request = await wire.ReadAsync(4, 0, 1);
        request.Request(0x1000001 + contract.Methods.TakeWhile(m => m.Name != "Add").Count());
        request.End(I32(41));
        await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
        Check(await accepted.WaitAsync(ct) == 42 && peer.IsActive, "Withdrawal disturbed the next request.");

        async IAsyncEnumerable<int> Forward(IAsyncEnumerable<int> source, SharpLinkUnaryCallContext context)
        {
            await using var reader = source.GetAsyncEnumerator(context.CancellationToken);
            var read = reader.MoveNextAsync();
            queued.TrySetResult();
            if (await read) yield return reader.Current;
        }
    }
}
