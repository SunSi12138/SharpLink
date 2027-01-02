using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class MessageSourceProbe(Action<string> checkpoint, bool throwOnDispose, bool empty = false)
        : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal CancellationToken Token;
        internal int Moves, Reads, Disposals;
        internal readonly InvalidOperationException CleanupError = new("Message source cleanup failed.");

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            checkpoint("factory");
            return this;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            await Task.Yield();
            Moves++;
            checkpoint("move");
            return !empty && Moves == 1;
        }

        public int Current
        {
            get
            {
                Reads++;
                checkpoint("current");
                return 1;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Disposals++;
            await Task.Yield();
            if (throwOnDispose) throw CleanupError;
        }
    }

    [Test]
    public async Task CancelledGeneratedUploadDoesNotReadLateCurrentWithMessageHooks()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var ct = guard.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new MessageSourceProbe(step =>
        {
            if (step != "move") return;
            entered.TrySetResult();
            resume.Wait(ct);
        }, throwOnDispose: false);
        var hooks = 0;
        var pipe = "n5-intercept-upload-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<ITypedShapeProbe>(new TypedShapeProbe(), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.RequestMessages<int>((item, _) =>
        {
            Interlocked.Increment(ref hooks);
            return item;
        })], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<ITypedShapeProbe>();
        var call = proxy.UploadSingleAsync(0, source, caller.Token).AsTask();
        ChangeReceipt change;
        try
        {
            await entered.Task.WaitAsync(ct);
            using var registration = source.Token.Register(() => cancelled.TrySetResult());
            await caller.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => call.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            await cancelled.Task.WaitAsync(ct);
            change = await client.ReplaceInterceptorsAsync([], outbound: true);
            Check(!change.Retirement.ReferencesReleased && source.Disposals == 0, "The upload lost its physical lease.");
        }
        finally { resume.Set(); }
        await change.Retirement.WaitAsync(ct);
        Check(source.Moves == 1 && source.Reads == 0 && hooks == 0 && source.Disposals == 1,
            "Late upload progress reached user code or skipped cleanup.");
    }

    [Test]
    [Arguments(false, "factory")]
    [Arguments(true, "move")]
    [Arguments(false, "current")]
    [Arguments(false, "first")]
    [Arguments(true, "first")]
    [Arguments(false, "last")]
    [Arguments(true, "last")]
    [Arguments(true, "throw")]
    [Arguments(false, "eof")]
    [Arguments(true, "abandon")]
    public async Task GeneratedMessageBoundaryKeepsTheFirstFailureAndHookOrder(bool response, string stop)
    {
        using var caller = new CancellationTokenSource();
        using var consumer = new CancellationTokenSource();
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(100);
        var source = new MessageSourceProbe(Checkpoint, throwOnDispose: true, empty: stop == "eof");
        var hooks = new List<int>();
        var failure = new InvalidOperationException("Message hook failed.");
        var chain = new RpcGeneratedUnaryInterceptors([Registration(1).Stage, Registration(2).Stage]);
        var facts = new SharpLinkCallContextValue("session", null, null, RpcDeadline.Create(limit, clock), clock);
        var entry = new RpcGeneratedEntryDeadline(facts, new RpcServerInterceptorSnapshot(chain, 1, null, null));
        var method = new RpcMethodDescriptor(1, 2, RpcMethodKind.DuplexStreaming, true, true, false, null, ClientStreamCount: 1);
        var stream = response ? entry.InterceptResponseMessages(source, method, caller.Token)
            : entry.InterceptRequestMessages(source, method, caller.Token, payloadNullable: false);
        var reader = stream.GetAsyncEnumerator(consumer.Token);
        if (stop == "abandon")
        {
            Check(await reader.MoveNextAsync() && reader.Current == 12, "Lost the transformed output.");
            await ExpectAsync<InvalidOperationException>(() => reader.DisposeAsync().AsTask(), e => ReferenceEquals(e, source.CleanupError));
        }
        else
        {
            var read = reader.MoveNextAsync().AsTask();
            if (stop is "throw" or "eof")
                await ExpectAsync<InvalidOperationException>(() => read, e => ReferenceEquals(e, stop == "throw" ? failure : source.CleanupError));
            else if (stop == "last")
                await ExpectAsync<SharpLinkException>(() => read, e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
            else
                await ExpectAsync<OperationCanceledException>(() => read, e =>
                    e.CancellationToken == (stop is "move" or "first" ? consumer.Token : caller.Token));
            await reader.DisposeAsync();
        }
        var count = stop switch { "throw" or "first" => 1, "last" or "abandon" => 2, _ => 0 };
        int[] order = response ? [2, 1] : [1, 2];
        Check(hooks.SequenceEqual(order.Take(count)), "A message hook ran late or out of order.");
        Check(source.Moves == (stop == "factory" ? 0 : 1) && source.Reads == (stop is "factory" or "move" or "eof" ? 0 : 1)
            && source.Disposals == 1, "The message source crossed a cancelled boundary or was not disposed exactly once.");

        void Checkpoint(string step)
        {
            if (step != stop) return;
            if (stop == "last") clock.Advance(limit);
            if (stop is "move" or "first") consumer.Cancel();
            else caller.Cancel();
        }

        SharpLinkInterceptorRegistration Registration(int index)
        {
            return response ? SharpLinkInterceptorRegistration.ResponseMessages<int>(Hook)
                : SharpLinkInterceptorRegistration.RequestMessages<int>(Hook);

            int Hook(int value, SharpLinkUnaryCallContext context)
            {
                hooks.Add(index);
                if (stop == "throw") throw failure;
                Checkpoint(hooks.Count == 1 ? "first" : "last");
                return index == 1 ? value + 10 : value * 2;
            }
        }
    }
}
