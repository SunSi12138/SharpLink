using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Neither frame can reach its reader until both writers have submitted it.
    // The actual Pipe flush then requires the opposite reader to consume it.
    private sealed class BindBarrier
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        internal Task MeetAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref _arrivals) == 2) _both.SetResult();
            return _both.Task.WaitAsync(token);
        }
    }

    private sealed class CrossedBindWriter(PipeWriter output, BindBarrier requests, BindBarrier replies) : PipeWriter
    {
        private readonly ArrayBufferWriter<byte> _batch = new();
        internal int? Status;
        internal bool SentReady;

        public override Memory<byte> GetMemory(int sizeHint = 0) => _batch.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => _batch.GetSpan(sizeHint);
        public override void Advance(int bytes) => _batch.Advance(bytes);
        public override void CancelPendingFlush() => output.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => output.Complete(exception);

        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            var bytes = _batch.WrittenMemory;
            if (!SentReady && bytes.Length >= 16)
            {
                var kind = (PeerOp)bytes.Span[1];
                var id = BinaryPrimitives.ReadInt64LittleEndian(bytes.Span[8..]);
                // The listener answers the first forward Bind before starting its own.
                if ((bytes.Span[2], id) is (0, 2) or (1, 1))
                {
                    if (kind == PeerOp.Bind) await requests.MeetAsync(cancellationToken);
                    if (kind == PeerOp.BindAck)
                    {
                        Status = BinaryPrimitives.ReadInt32LittleEndian(bytes.Span[16..]);
                        await replies.MeetAsync(cancellationToken);
                    }
                }
                if (kind == PeerOp.Control && bytes.Span[16..] is [3, 0, 0, 0, 0, 0]) SentReady = true;
            }
            var result = await output.WriteAsync(bytes, cancellationToken);
            _batch.Clear();
            return result;
        }
    }

    private sealed class CrossedBindEnd(Pipe input, Pipe output, BindBarrier requests, BindBarrier replies)
        : ITransportConnection
    {
        internal readonly CrossedBindWriter Writer = new(output.Writer, requests, replies);
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;
        public PipeReader Input => input.Reader;
        public PipeWriter Output => Writer;

        public async ValueTask DisposeAsync()
        {
            await Output.CompleteAsync();
            await Input.CompleteAsync();
            Closed.TrySetResult();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RequiredBindingsCrossUnderPipeBackpressure(bool reject)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = guard.Token;
        var options = new PipeOptions(pauseWriterThreshold: 16, resumeWriterThreshold: 8);
        var forward = new Pipe(options);
        var reverse = new Pipe(options);
        var requests = new BindBarrier();
        var replies = new BindBarrier();
        var dialer = new CrossedBindEnd(reverse, forward, requests, replies);
        var listener = new CrossedBindEnd(forward, reverse, requests, replies);
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connected = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(new SingleConnectionListener(listener)))
            .AllowAnonymous("api").RequireContract<INodeV5Counter>("api")
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder()
            .Dial("hub", () => new SingleConnectionClientFactory(dialer)).AllowAnonymous("hub")
            .RequireContract<INodeV5Counter>("hub").RequireContract<IObservedRead>("hub")
            .OnPeerConnected(peer => { connected.TrySetResult(peer); return default; }).Build();
        await using var first = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var second = reject ? null :
            await server.CreateServiceAsync<IObservedRead>(new ObservedRead(), Expose.On("api"), ct);
        await using var callback = reject ? null :
            await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));

        var opening = client.OpenSessionAsync("hub", ct);
        var closed = Task.WhenAll(dialer.Closed.Task, listener.Closed.Task);
        if (reject)
        {
            await ExpectAsync<SharpLinkException>(() => opening.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.NotFound);
            await closed.WaitAsync(ct);
            Check(dialer.Writer.Status == (int)SharpLinkErrorCode.NotFound &&
                  listener.Writer.Status == (int)SharpLinkErrorCode.NotFound,
                "Both crossed Bind requests must receive a rejection.");
            Check(!dialer.Writer.SentReady && !listener.Writer.SentReady &&
                  !connected.Task.IsCompleted && !accepted.Task.IsCompleted &&
                  client.RegisteredSessionCount == 0 && server.RegisteredSessionCount == 0,
                "A peer became ready after rejecting a required binding.");
            return;
        }

        var outgoing = await opening.WaitAsync(ct);
        var incoming = await accepted.Task.WaitAsync(ct);
        Check(ReferenceEquals(outgoing, await connected.Task.WaitAsync(ct)) &&
              dialer.Writer.Status == 0 && listener.Writer.Status == 0 &&
              dialer.Writer.SentReady && listener.Writer.SentReady,
            "Both crossed grants and both Ready frames must precede publication.");
        Check((await outgoing.GetProxy<IObservedRead>().Load(ct)).Length == 4096 &&
              await incoming.GetProxy<INodeV5Counter>().Add(40, ct) == 42,
            "The crossed grants did not support calls in both directions.");
        await outgoing.DisposeAsync().AsTask().WaitAsync(ct);
        await Task.WhenAll(closed, incoming.Completion).WaitAsync(ct);
        Check(client.RegisteredSessionCount == 0 && server.RegisteredSessionCount == 0,
            "A closed peer remained registered.");
    }
}
