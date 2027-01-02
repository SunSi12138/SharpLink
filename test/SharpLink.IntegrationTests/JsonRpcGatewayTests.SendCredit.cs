using System.Text;
using System.Text.Json;
using System.Threading.Tasks.Sources;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    // Resume the pump inline so the first item reaches the writer (or its queue)
    // before the test injects a credit. No timing assumption about serialization.
    private sealed class SteppedItem : IJsonInboundLifetime, IAsyncEnumerable<int>, IAsyncEnumerator<int>, IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _move;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IAsyncEnumerable<int> Block(CancellationToken cancellationToken) => this;
        public ValueTask Save(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y) => throw new NotSupportedException();
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public int Current => 42;
        public ValueTask<bool> MoveNextAsync() => Ready.Task.IsCompleted ? new(false) : new(this, _move.Version);
        public ValueTaskSourceStatus GetStatus(short token) => _move.GetStatus(token);
        public bool GetResult(short token) => _move.GetResult(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _move.OnCompleted(continuation, state, token, flags);
            Ready.SetResult();
        }
        internal void YieldItem() => _move.SetResult(true);
        public ValueTask DisposeAsync()
        {
            Disposed.SetResult();
            return default;
        }
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public async Task StreamCreditCanOnlyReplaceAnItemOnceItsWriteStarts(bool reverse, bool queued)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = PeerGateway();
        var source = new SteppedItem();
        gateway.RegisterService<IJsonInboundLifetime>(source);
        gateway.RegisterPeerContract<IJsonFlow>(static _ => true);
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "credit", identity, send: (message, token) =>
        {
            frames.Add(Parse(message));
            return frames.Count == 2 ? new ValueTask(resume.Task.WaitAsync(token)) : default;
        });
        await session.RunAsync(DriveAsync, guard.Token);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(session, token);
            Task<int>? upload = null;
            Task<byte[]?>? response = null;
            if (reverse)
            {
                var peer = await ConnectedAsync(gateway, token);
                upload = peer.GetProxy<IJsonFlow>().First(source, token).AsTask();
                await ControlAsync("""
                    {"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"l:1","inputCredit":{"x":1}}}
                    """);
            }
            else
            {
                response = session.DispatchAsync("""
                    {"jsonrpc":"2.0","id":8,"method":"IJsonInboundLifetime.Block","_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}
                    """u8.ToArray(), token).AsTask();
            }

            await source.Ready.Task.WaitAsync(token);
            var blocker = queued ? session.SendAsync("{}"u8.ToArray(), token).AsTask() : Task.CompletedTask;
            try
            {
                source.YieldItem();
                Check(frames.Count == 2 && !source.Disposed.Task.IsCompleted);
                if (queued) Check(!blocker.IsCompleted && !frames[1].EnumerateObject().Any());
                else Check(OutputParams(frames[1], "item", "d:1").GetProperty("seq").GetInt32() == 0);
                var call = reverse ? "l:1" : "d:1";
                var slot = reverse ? "x" : "$out";
                await ControlAsync($$$"""
                    {"jsonrpc":"2.0","method":"$/stream/credit","params":{"call":"{{{call}}}","slot":"{{{slot}}}","credit":1}}
                    """);
                if (queued)
                {
                    // Bound the wait even if over-credit is wrongly accepted. The first fault must win.
                    await ControlAsync($$$"""{"jsonrpc":"2.0","method":"$/stream/cancel","params":{"call":"{{{call}}}"}}""");
                    await source.Disposed.Task.WaitAsync(token);
                }
            }
            finally { resume.TrySetResult(); }
            await blocker.WaitAsync(token);
            if (reverse)
            {
                await PeerFailureAsync(upload!, SharpLinkErrorCode.InvalidArgument, token);
                Check(frames.Count == 3);
                new ReverseOutput(CallbackId(frames[0]), "l:1").CheckCancel(frames[2]);
            }
            else
            {
                var reply = Parse((await response!.WaitAsync(token))!);
                if (queued)
                    Check(Error(reply) == -32602 && reply.GetProperty("id").GetInt32() == 8 && frames.Count == 2);
                else
                {
                    CheckOutputResult(reply, 8, "d:1", 1);
                    Check(frames.Count == 3 && OutputParams(frames[2], "complete", "d:1").GetProperty("count").GetInt32() == 1);
                }
            }
            return null;

            async Task ControlAsync(string json)
                => Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(json), token) is null);
        }
    }
}
