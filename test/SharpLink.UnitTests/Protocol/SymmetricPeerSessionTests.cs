using System.IO.Pipelines;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Protocol;

public sealed class SymmetricPeerSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class Connected : IAsyncDisposable
    {
        public SymmetricPeerSession Dialer { get; }
        public SymmetricPeerSession Listener { get; }

        public Connected(int depth = 8, int budget = 64 * 1024 * 1024)
        {
            var up = new Pipe();
            var down = new Pipe();
            Dialer = new SymmetricPeerSession("up", "hub", PeerTransportRole.Dialer, down.Reader, up.Writer,
                maxInboundConcurrentCalls: 1, maxCallbackDepth: depth, maxBufferedBytes: budget);
            Listener = new SymmetricPeerSession("down", null, PeerTransportRole.Listener, up.Reader, down.Writer,
                maxInboundConcurrentCalls: 1, maxCallbackDepth: depth, maxBufferedBytes: budget);
        }

        public async ValueTask DisposeAsync()
            => await Task.WhenAll(Dialer.DisposeAsync().AsTask(), Listener.DisposeAsync().AsTask()).WaitAsync(Timeout);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task<SharpLinkException> ExpectFailureAsync(Task task, SharpLinkErrorCode code)
    {
        try { await task.WaitAsync(Timeout); }
        catch (SharpLinkException error) when (error.Code == code) { return error; }
        throw new InvalidOperationException($"Expected peer error {code}.");
    }

    [Test]
    public async Task SaturatedPeersShouldAllowCorrelatedCallbacksButLimitRecursiveDepth()
    {
        await using var peers = new Connected(depth: 1);
        using var timeout = new CancellationTokenSource(Timeout);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;

        static ValueTask<ReadOnlyMemory<byte>> Echo(PeerInboundCallContext ctx) => ValueTask.FromResult(ctx.Payload);
        var upEcho = peers.Dialer.RegisterInboundHandler(Echo);
        var downEcho = peers.Listener.RegisterInboundHandler(Echo);
        async ValueTask<ReadOnlyMemory<byte>> Callback(PeerInboundCallContext ctx)
        {
            if (Interlocked.Increment(ref arrivals) == 2)
                ready.TrySetResult();
            await ready.Task.WaitAsync(timeout.Token);
            var route = ctx.Session.TransportRole == PeerTransportRole.Dialer ? downEcho : upEcho;
            return await ctx.Session.InvokeRawAsync(route, ctx.Payload, cancellationToken: ctx.CancellationToken);
        }
        var up = peers.Dialer.RegisterInboundHandler(Callback);
        var down = peers.Listener.RegisterInboundHandler(Callback);
        var result = await Task.WhenAll(
            peers.Listener.InvokeRawAsync(up, "left"u8.ToArray(), cancellationToken: timeout.Token).AsTask(),
            peers.Dialer.InvokeRawAsync(down, "right"u8.ToArray(), cancellationToken: timeout.Token).AsTask())
            .WaitAsync(timeout.Token);
        Require(result[0].Span.SequenceEqual("left"u8) && result[1].Span.SequenceEqual("right"u8),
            "Each saturated peer must receive its own callback result.");

        var recurse = peers.Listener.RegisterInboundHandler(ctx =>
            ctx.Session.InvokeRawAsync(up, ctx.Payload, cancellationToken: ctx.CancellationToken));
        await ExpectFailureAsync(peers.Dialer.InvokeRawAsync(recurse, default, cancellationToken: timeout.Token).AsTask(),
            SharpLinkErrorCode.ResourceExhausted);
    }

    [Test]
    public async Task RoundTripShouldSeparateHeadersAndPreserveErrorDetails()
    {
        await using var peers = new Connected();
        var route = peers.Listener.RegisterInboundWithMetadataHandler((ctx, headers) =>
        {
            Require(headers is { Count: 1 } && headers[0].Value == "outbound" && ctx.Payload.Span.SequenceEqual("hi"u8),
                "Request headers or remaining time budget leaked into the payload.");
            var metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("direction", "inbound"));
            return ValueTask.FromResult(new SymmetricPeerSession.Reply("bye"u8.ToArray(), metadata));
        });
        var request = new SharpLinkMetadata(new KeyValuePair<string, string>("direction", "outbound"));
        var reply = await peers.Dialer.InvokeWithMetadataAsync(route, "hi"u8.ToArray(), request, Timeout)
            .AsTask().WaitAsync(Timeout);
        Require(reply.Body.Span.SequenceEqual("bye"u8) && reply.Metadata is { Count: 1 } responseHeaders &&
            responseHeaders[0].Value == "inbound", "Response headers must be separate from the result.");
        var fail = peers.Listener.RegisterInboundHandler(_ =>
            throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, 42, "missing value"));
        var failure = await ExpectFailureAsync(peers.Dialer.InvokeRawAsync(fail, default).AsTask(),
            SharpLinkErrorCode.InvalidArgument);
        Require(failure.DetailCode == 42 && failure.Message == "missing value", "Peer error detail was lost.");
    }

    [Test]
    public async Task NamedStreamsShouldCompleteIndependentlyAndDrainWithTheirOwnTrailers()
    {
        await using var peers = new Connected();
        using var deadline = new CancellationTokenSource(Timeout);
        var accepted = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var route = peers.Listener.RegisterInboundHandler(async context =>
        {
            accepted.TrySetResult(context.RequestId);
            await release.Task.WaitAsync(deadline.Token);
            return context.Payload;
        });
        var call = peers.Dialer.InvokeRawAsync(route, default, cancellationToken: deadline.Token).AsTask();
        var id = await accepted.Task.WaitAsync(deadline.Token);
        var first = peers.Listener.WaitForInboundStreamResultAsync(id, 2);
        var second = peers.Listener.WaitForInboundStreamResultAsync(id, 3);
        var drain = peers.Listener.InitiateGoAwayAsync().AsTask();
        Require(!drain.IsCompleted, "GoAway must wait for registered streams.");
        var trailers = new SharpLinkMetadata(new KeyValuePair<string, string>("tail", "three"));
        await peers.Dialer.SendBulkStreamAsync(id, 3, "third"u8.ToArray(), 2, trailers: trailers)
            .AsTask().WaitAsync(Timeout);
        var three = await second.WaitAsync(Timeout);
        Require(three.Body.AsSpan().SequenceEqual("third"u8) && three.Trailers?[0].Value == "three",
            "The completed stream lost its trailers or payload.");
        Require(!first.IsCompleted && !drain.IsCompleted, "Completing one stream must not close a sibling.");
        await peers.Dialer.SendBulkStreamAsync(id, 2, "second"u8.ToArray(), 1).AsTask().WaitAsync(Timeout);
        var two = await first.WaitAsync(Timeout);
        release.TrySetResult();
        await call.WaitAsync(deadline.Token);
        await drain.WaitAsync(Timeout);
        Require(two.Body.AsSpan().SequenceEqual("second"u8) && two.Trailers is null,
            "Sibling streams shared payload or trailers.");
        Require(peers.Listener.ActiveIncomingStreamCount == 0 && peers.Listener.BufferedStreamBytes == 0,
            "Consumed stream storage must be released.");
    }

    [Test]
    public async Task ReverseCancellationAndTransportClosureShouldStopRemoteHandlers()
    {
        await using var peers = new Connected();
        using var caller = new CancellationTokenSource(Timeout);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var route = peers.Dialer.RegisterInboundHandler(async ctx =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout, ctx.CancellationToken); }
            catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
            {
                stopped.TrySetResult();
                throw;
            }
            return ctx.Payload;
        });
        var reverse = peers.Listener.InvokeRawAsync(route, default, cancellationToken: caller.Token).AsTask();
        await entered.Task.WaitAsync(Timeout);
        caller.Cancel();
        try { await reverse.WaitAsync(Timeout); }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
        Require(reverse.IsCanceled, "Local cancellation must terminate the reverse call.");
        await stopped.Task.WaitAsync(Timeout);

        entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = peers.Listener.InvokeRawAsync(route, default).AsTask();
        await entered.Task.WaitAsync(Timeout);
        await peers.Listener.DisposeAsync().AsTask().WaitAsync(Timeout);
        await ExpectFailureAsync(interrupted, SharpLinkErrorCode.ConnectionClosed);
        await stopped.Task.WaitAsync(Timeout);
        await peers.Dialer.Completion.WaitAsync(Timeout);
    }

    [Test]
    public async Task AnonymousSessionsShouldBeAddressableOnlyByPhysicalIdAndDisappearOnDrain()
    {
        await using var peers = new Connected();
        var registry = new SharpLinkPeerRegistry();
        registry.Register(peers.Listener);
        registry.Register(peers.Dialer);
        Require(registry.ActivePeerCount == 1 && registry.ActiveSessionCount == 2, "Unexpected peer identities.");
        Require(registry.TryGetSessionById("down", out var match) && ReferenceEquals(match, peers.Listener) &&
            !registry.TryGetSession("down", out _), "Anonymous sessions must not enter a peer pool.");
        await peers.Listener.InitiateGoAwayAsync().AsTask().WaitAsync(Timeout);
        Require(!registry.TryGetSessionById("down", out _), "A draining connection was selected.");
    }

    [Test]
    public async Task AbandoningARequestShouldTerminateSiblingWaitersWithoutBlockingDrain()
    {
        await using var peers = new Connected();
        using var stop = new CancellationTokenSource();
        var id = peers.Dialer.AllocateOutboundRequestId();
        var first = peers.Listener.WaitForInboundStreamAsync(id, 1, stop.Token);
        var sibling = peers.Listener.WaitForInboundStreamAsync(id, 2);
        stop.Cancel();
        try { await first.WaitAsync(Timeout); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(first.IsCanceled, "Abandoned stream waiter did not cancel.");
        await ExpectFailureAsync(sibling, SharpLinkErrorCode.Cancelled);
        await peers.Listener.InitiateGoAwayAsync().AsTask().WaitAsync(Timeout);
        Require(peers.Listener.ActiveIncomingStreamCount == 0, "A cancelled request retained a stream.");
    }

    [Test]
    public async Task FailedRequestShouldAlsoCompleteItsPendingOutputStream()
    {
        await using var peers = new Connected();
        using var timeout = new CancellationTokenSource(Timeout);
        var accepted = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var route = peers.Listener.RegisterInboundHandler(async ctx =>
        {
            accepted.TrySetResult(ctx.RequestId);
            await reject.Task.WaitAsync(timeout.Token);
            throw new SharpLinkException(SharpLinkErrorCode.Aborted, "Stream was not opened.");
        });
        var call = peers.Dialer.InvokeRawAsync(route, default, cancellationToken: timeout.Token).AsTask();
        var id = await accepted.Task.WaitAsync(timeout.Token);
        var output = peers.Dialer.WaitForInboundStreamAsync(id, 7);
        reject.TrySetResult();
        await ExpectFailureAsync(call, SharpLinkErrorCode.Aborted);
        await ExpectFailureAsync(output, SharpLinkErrorCode.Aborted);
        await peers.Dialer.InitiateGoAwayAsync().AsTask().WaitAsync(timeout.Token);
    }

    [Test]
    public async Task OversizedReplyShouldFailOnlyItsCallAndLeaveTheSessionUsableForOneWay()
    {
        await using var peers = new Connected(budget: 256);
        var large = peers.Listener.RegisterInboundHandler(_ =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[257]));
        await ExpectFailureAsync(peers.Dialer.InvokeRawAsync(large, default).AsTask(),
            SharpLinkErrorCode.ResourceExhausted);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = peers.Listener.RegisterInboundHandler(ctx =>
        {
            observed.TrySetResult();
            return ValueTask.FromResult(ctx.Payload);
        });
        await peers.Dialer.SendOneWayAsync(signal, default).AsTask().WaitAsync(Timeout);
        await observed.Task.WaitAsync(Timeout);
        Require(peers.Dialer.ActiveOutboundCallCount == 0, "OneWay waited for a response.");
    }

    [Test]
    public async Task WriterFailureShouldWakeBothTheFlushingFrameAndBudgetWaiters()
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var sender = new PeerPrioritySendScheduler(pipe.Writer, normalQueueBudgetBytes: 1);
        try
        {
            var writing = sender.EnqueueAsync(new byte[] { 1 }, RpcFramePriority.Request).AsTask();
            var read = await pipe.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            pipe.Reader.AdvanceTo(read.Buffer.Start, read.Buffer.Start);
            var waiting = sender.EnqueueAsync(new byte[] { 2 }, RpcFramePriority.BulkStream).AsTask();
            Require(!writing.IsCompleted && !waiting.IsCompleted, "Backpressure should hold both reservations.");
            pipe.Reader.Complete();
            await ExpectFailureAsync(writing, SharpLinkErrorCode.ConnectionClosed);
            await ExpectFailureAsync(waiting, SharpLinkErrorCode.ConnectionClosed);
            Require(sender.NormalQueuedBytes == 0, "A failed writer leaked normal lane capacity.");
        }
        finally
        {
            pipe.Reader.Complete();
            pipe.Writer.Complete();
        }
    }
}
