using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class ReplyProbe : IWriteCompletion
    {
        internal readonly TaskCompletionSource<Exception?> Outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Signals;

        public void Flushed(Exception? error)
        {
            Interlocked.Increment(ref Signals);
            Outcome.TrySetResult(error);
        }
    }

    [Test]
    public async Task RequestReceiptRemainsIndependentOfTheLogicalResult()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var early = new PeerWriter.RequestCompletion<int>();
        var before = early.RequestFlush;
        early.SetResult(42);
        Check(!before.IsCompleted, "A logical response released the physical request.");
        ((IWriteCompletion)early).Flushed(new RpcDeliveryException(true));
        await ExpectAsync<RpcDeliveryException>(() => before.WaitAsync(ct), error => error.OutcomeUnknown);
        Check(await early.Task.WaitAsync(ct) == 42, "A late write failure replaced the acknowledged response.");

        var withdrawn = new PeerWriter.RequestCompletion<int>();
        var cancelled = new CancellationToken(true);
        ((IWriteCompletion)withdrawn).Flushed(new OperationCanceledException(cancelled));
        await ExpectAsync<OperationCanceledException>(() => withdrawn.RequestFlush.WaitAsync(ct),
            error => error.CancellationToken == cancelled);
        Check(withdrawn.RequestFlush.IsCanceled && !withdrawn.Task.IsCompleted,
            "A withdrawn frame published an unrelated terminal.");

        var written = new PeerWriter.RequestCompletion<int>();
        ((IWriteCompletion)written).Flushed(null);
        Check(written.RequestFlush.IsCompletedSuccessfully && !written.Task.IsCompleted,
            "A successful write completed the logical result.");
        var pending = new PeerWriter.RequestCompletion<int>();
        var waiter = pending.RequestFlush;
        Check(!waiter.IsCompleted, "An earlier write satisfied a pending request.");
        ((IWriteCompletion)pending).Flushed(null);
        await waiter.WaitAsync(ct);

        // Start the observer and the single writer in opposite orders.
        // Either publication must release the same waiter without a lost wake.
        var requests = Enumerable.Range(0, 512).Select(_ => new PeerWriter.RequestCompletion<int>()).ToArray();
        var publishing = Task.Run(() =>
        {
            foreach (IWriteCompletion request in requests) request.Flushed(null);
        }, ct);
        var receipts = requests.Reverse().Select(request => request.RequestFlush).ToArray();
        await Task.WhenAll(receipts).WaitAsync(ct);
        await publishing.WaitAsync(ct);
        Check(requests.All(request => !request.Task.IsCompleted), "A physical flush published a response.");
    }

    [Test]
    public async Task DirectRepliesSignalOnePhysicalOutcomeAndNeverSignalARejectedWrite()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var clock = new ManualTimeProvider();
        var limits = new NodeLimits { SendTimeout = TimeSpan.FromSeconds(2) };
        var writer = new PeerWriter(pipe.Writer, limits, 1024, clock);
        var rejected = new ReplyProbe();
        var success = new ReplyProbe();
        var submitted = new ReplyProbe();
        var queued = new ReplyProbe();

        await ExpectAsync<SharpLinkException>(() =>
        {
            writer.SendResponse(new(PeerOp.Response, 0, 1, new byte[1025]), rejected);
            return Task.CompletedTask;
        }, error => error.Code == SharpLinkErrorCode.ResourceExhausted);

        writer.SendResponse(new(PeerOp.Response, 0, 2, new byte[8]), success);
        var pump = writer.RunAsync(ct);
        var read = await pipe.Reader.ReadAsync(ct);
        Check(success.Signals == 0 && writer.ResidentBytes == 24, "A blocked response completed early.");
        pipe.Reader.AdvanceTo(read.Buffer.End);
        Check(await success.Outcome.Task.WaitAsync(ct) == null, "The first flush failed.");

        writer.SendResponse(new(PeerOp.Response, 0, 3, new byte[8]), submitted);
        read = await pipe.Reader.ReadAsync(ct);
        writer.SendResponse(new(PeerOp.Response, 0, 4, new byte[8]), queued);
        Check(writer.ResidentBytes == 48 && submitted.Signals == 0 && queued.Signals == 0, "Response holds were lost.");
        while (!clock.HasActiveTimerAt(limits.SendTimeout.Ticks)) await Task.Delay(1, ct);
        clock.Advance(limits.SendTimeout);
        await ExpectAsync<OperationCanceledException>(() => pump.WaitAsync(ct), _ => !ct.IsCancellationRequested);
        Check(await submitted.Outcome.Task.WaitAsync(ct) is RpcDeliveryException { OutcomeUnknown: true } &&
            await queued.Outcome.Task.WaitAsync(ct) is RpcDeliveryException { OutcomeUnknown: false },
            "The writer lost the physical submission boundary.");
        Check(writer.ResidentBytes == 0 && success.Signals == 1 && queued.Signals == 1 &&
            submitted.Signals == 1 && rejected.Signals == 0, "A reply was lost, repeated or accepted after rejection.");
        pipe.Reader.AdvanceTo(read.Buffer.End);
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }

    private sealed class DelayedReturn : IJsonQuotaProbe, IAsyncDisposable
    {
        internal readonly TaskCompletionSource Disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? Return;
        internal CancellationToken InvocationToken;
        internal bool ActiveOnEntry, CancelledOnDispose;
        internal int Disposals;

        public ValueTask<int> Hold(int id, CancellationToken cancellationToken)
        {
            InvocationToken = cancellationToken;
            ActiveOnEntry = cancellationToken.CanBeCanceled && !cancellationToken.IsCancellationRequested;
            Entered.SetResult();
            return Return == null ? new(id) : WaitAsync(Return.Task, id);

            static async ValueTask<int> WaitAsync(Task gate, int value)
            {
                await gate;
                return value;
            }
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            CancelledOnDispose = InvocationToken.IsCancellationRequested;
            Disposing.SetResult();
            return new(Release.Task);
        }
    }

    [Test]
    public Task EarlyUnaryReplyKeepsTheInvocationAliveAcrossLaterDispatches()
        => CheckReplyLifetimeAsync(pauseHandler: false);

    [Test]
    public Task PendingUnaryHandlerKeepsItsTokenUntilReturnAcrossLaterDispatches()
        => CheckReplyLifetimeAsync(pauseHandler: true);

    private static async Task CheckReplyLifetimeAsync(bool pauseHandler)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-direct-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("rpc", pipe).AllowAnonymous("rpc").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("rpc", pipe).AllowAnonymous("rpc").Build();
        var held = new DelayedReturn();
        if (pauseHandler) held.Return = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var registration = await server.CreateServiceAsync<IJsonQuotaProbe>(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1) return held;
            var next = new DelayedReturn();
            next.Release.SetResult();
            return next;
        }, RpcLifetime.Call, Expose.On("rpc"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("rpc", ct)).GetProxy<IJsonQuotaProbe>();
        try
        {
            var first = proxy.Hold(0, ct).AsTask();
            if (held.Return != null)
            {
                await held.Entered.Task.WaitAsync(ct);
                for (var i = 1; i <= 64; ++i)
                    Check(await proxy.Hold(-i, ct) == -i, "A later dispatch reused the running handler.");
                while (server.AdmissionSnapshot.Active > 1) await Task.Delay(1, ct);
                Check(server.AdmissionSnapshot.Active == 1 && !held.InvocationToken.IsCancellationRequested &&
                    !held.InvocationToken.WaitHandle.WaitOne(0) && !first.IsCompleted && !held.Disposing.Task.IsCompleted,
                    "Later replies cancelled or released the running invocation.");
                held.Return.SetResult();
            }
            await held.Disposing.Task.WaitAsync(ct);
            Check(await first.WaitAsync(ct) == 0, "A reply waited for service disposal.");
            Check(held.ActiveOnEntry && held.CancelledOnDispose && held.Disposals == 1,
                "Completion must signal the call token after execution and before service disposal.");
            for (var i = 1; i <= 64; ++i)
                Check(await proxy.Hold(i, ct) == i, "A reused dispatch returned a stale result.");
            while (server.AdmissionSnapshot.Active > 1) await Task.Delay(1, ct);
            // The final signal protects registered callbacks. The source itself
            // must remain usable until this outstanding disposal has returned.
            Check(server.AdmissionSnapshot.Active == 1 && held.InvocationToken.IsCancellationRequested &&
                held.InvocationToken.WaitHandle.WaitOne(0) && held.Disposals == 1,
                "A completed flush released the outstanding scope or its cancellation source.");
        }
        finally
        {
            held.Return?.TrySetResult();
            held.Release.TrySetResult();
        }
        while (!SourceDisposed(held.InvocationToken) || server.AdmissionSnapshot.Active != 0)
            await Task.Delay(1, ct);
        Check(held.Disposals == 1 && held.InvocationToken.IsCancellationRequested &&
            calls == (pauseHandler ? 129 : 65) && await proxy.Hold(65, ct) == 65,
            "Late cleanup affected a new invocation.");

        static bool SourceDisposed(CancellationToken token)
        {
            try { _ = token.WaitHandle; return false; }
            catch (ObjectDisposedException) { return true; }
        }
    }
}
