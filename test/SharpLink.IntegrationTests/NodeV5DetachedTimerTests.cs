using System.IO.Pipelines;
using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // EOF alone can race the session's first instruction after transport disposal.
    // Observe that continuation returning, either suspended at the cleanup join
    // or having already disposed the session service and detached the peer.
    private sealed class ObservedClosePipe(Pipe input, Pipe output) : ITransportConnection, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _close = new() { RunContinuationsAsynchronously = true };
        internal readonly TaskCompletionSource Resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id { get; } = Guid.NewGuid().ToString();
        public PipeReader Input => input.Reader;
        public PipeWriter Output => output.Writer;
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;

        public ValueTask DisposeAsync()
        {
            Output.Complete();
            Input.Complete();
            return new(this, _close.Version);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _close.GetStatus(token);
        public void GetResult(short token) => _close.GetResult(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _close.OnCompleted(s =>
            {
                continuation(s);
                Resumed.TrySetResult();
            }, state, token, flags);
            _close.SetResult(true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SessionWaitsForInboundTimerAlreadyDisposingBeforeClose(bool drain)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new RetryCancellationClock();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        var transport = new ObservedClosePipe(incoming, outgoing);
        await using var remote = new DrainPipe(outgoing, incoming);
        var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(transport)).AllowAnonymous("wire").Build();
        var counter = new Counter(1);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int disposed = 0;
        try
        {
            await using var service = await node.CreateServiceAsync<INodeV5Counter>(_ => counter,
                RpcLifetime.Session, Expose.On("wire"), ct);
            var wire = new WirePeer(remote, ct);
            var peer = await OpenBudgetPeerAsync(node, wire, ct);
            await BindInboundAsync(wire, node.ResolveContract(typeof(INodeV5Counter)).Contract, nameof(INodeV5Counter.Add));
            Task? draining = null;
            clock.OnDispose = () =>
            {
                if (drain) draining = peer.InitiateGoAwayAsync(ct).AsTask();
                disposing.TrySetResult();
                release.Wait(ct);
                Interlocked.Increment(ref disposed);
            };
            try
            {
                await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(41)]);
                (await wire.ReadAsync(5, 1, 1)).End([.. new byte[8], .. I32(42)]);
                await disposing.Task.WaitAsync(ct);
                Check(node.AdmissionSnapshot.Active == 0, "Timer disposal retained the business permit.");
                if (drain)
                {
                    (await wire.ReadAsync(10, 1, 0)).End(I64(1));
                    await wire.WriteAsync(10, 0, 0, I64(0));
                    (await wire.ReadAsync(11, 1, 0)).End([]);
                    await wire.WriteAsync(11, 0, 0, []);
                    await draining!.WaitAsync(ct);
                }
                else await remote.Output.CompleteAsync();

                await transport.Resumed.Task.WaitAsync(ct);
                Check(counter.Released == 0 && node.RegisteredSessionCount == 1 && !peer.Completion.IsCompleted,
                    "Shutdown passed an inbound timer still being disposed after its response flushed.");
            }
            finally { release.Set(); }
            await peer.DisposeAsync().AsTask().WaitAsync(ct);
            Check(Volatile.Read(ref disposed) == 1 && counter.Released == 1 && node.RegisteredSessionCount == 0,
                "The timer and session service must each be released exactly once before detach.");
        }
        finally { await node.DisposeAsync().AsTask().WaitAsync(ct); }
    }
}
