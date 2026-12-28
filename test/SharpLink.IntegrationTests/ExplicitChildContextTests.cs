using System.Threading.Channels;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed class ExplicitChildContextTests
{
    [Test]
    public async Task InterleavedCallsFreezeOnlyTheirOwnDeadlineBeforeDeferredEnumeration()
    {
        var receiver = new ManualTimeProvider();
        var outgoing = new ManualTimeProvider();
        var service = new ExplicitChildService();
        await using var worker = new SerialEntryWorker();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback).UseTimeProvider(receiver)
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (request, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(
                    new SharpLinkAuthenticationContext(request.Payload.Span[0].ToString())))))
            .RequireAuthentication().AddInterceptor(worker).ReplaceService<IExplicitChildService>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = builder.Build();
        await server.StartAsync(guard.Token);

        ISharpLinkClient Connect(byte id, int seconds) => SharpLinkClientBuilder.Create()
            .UseTcp("127.0.0.1", port).UseTimeProvider(outgoing).UseRequestTimeout(TimeSpan.FromSeconds(seconds))
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { id }))).Build();

        async Task<IExplicitChildService> Prepare(ISharpLinkClient client, string label)
        {
            await client.ConnectAsync(guard.Token);
            var proxy = client.CreateProxy<IExplicitChildService>(new RpcProxyOptions
            {
                Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("label", label))
            });
            await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
            return proxy.Service;
        }

        await using var first = Connect(1, 5);
        await using var second = Connect(2, 30);
        await using var third = Connect(3, 90);
        var a = await Prepare(first, "A");
        var b = await Prepare(second, "B");
        service.Downstream = await Prepare(third, "child");
        var shortCall = a.ParentAsync().AsTask();
        var longCall = b.ParentAsync().AsTask();
        try
        {
            await service.BothEntered.Task.WaitAsync(guard.Token);
            if (shortCall.IsCompleted || longCall.IsCompleted)
                throw new InvalidOperationException("both handlers must genuinely suspend");
        }
        finally { service.Release.TrySetResult(); }
        if (await shortCall.WaitAsync(guard.Token) != "1:A" || await longCall.WaitAsync(guard.Token) != "2:B")
            throw new InvalidOperationException("interleaved calls crossed identities or metadata");

        // The parent clock is paused. If the child were resolved on MoveNext it would
        // receive the full budget again, instead of failing before any request was sent.
        outgoing.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(6));
        await using var expired = service.Short!.GetAsyncEnumerator(guard.Token);
        try
        {
            await expired.MoveNextAsync();
            throw new InvalidOperationException("a deferred stream restarted an expired child deadline");
        }
        catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.DeadlineExceeded) { }
        await using var live = service.Long!.GetAsyncEnumerator(guard.Token);
        if (!await live.MoveNextAsync() || live.Current != "3:child" || await live.MoveNextAsync() ||
            Volatile.Read(ref service.StreamEntries) != 1)
            throw new InvalidOperationException("a child ran after expiry or inherited parent identity/metadata");
    }

    // One reader enters both requests but does not serialize their physical completion.
    private sealed class SerialEntryWorker : ISharpLinkInterceptor, IAsyncDisposable
    {
        private readonly Channel<Action> _entries = Channel.CreateUnbounded<Action>();
        private readonly Task _worker;

        internal SerialEntryWorker() => _worker = Pump();

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var result = new TaskCompletionSource<TResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_entries.Writer.TryWrite(() => _ = Resume()))
                throw new InvalidOperationException("entry worker closed");
            return new ValueTask<TResponse>(result.Task);

            async Task Resume()
            {
                try { result.SetResult(await next.InvokeAsync(request)); }
                catch (Exception error) { result.SetException(error); }
            }
        }

        private async Task Pump()
        {
            await foreach (var entry in _entries.Reader.ReadAllAsync()) entry();
        }

        public async ValueTask DisposeAsync()
        {
            _entries.Writer.Complete();
            await _worker;
        }
    }
}

[RpcContract]
public interface IExplicitChildService : IService
{
    [NonCancellable]
    ValueTask<string> ParentAsync(SharpLinkCallContextValue call = default);

    [NonCancellable]
    IAsyncEnumerable<string> ChildAsync(SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default);
}

[RpcService]
public sealed class ExplicitChildService : IExplicitChildService
{
    internal readonly TaskCompletionSource BothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal IExplicitChildService Downstream = null!;
    internal IAsyncEnumerable<string>? Short, Long;
    internal int StreamEntries;
    private int _entered;

    public async ValueTask<string> ParentAsync(SharpLinkCallContextValue call = default)
    {
        if (Interlocked.Increment(ref _entered) == 2) BothEntered.TrySetResult();
        await Release.Task;
        var stream = Downstream.ChildAsync(call.ParentDeadline);
        var subject = SharpLinkAuthorization.GetRequiredAuthentication(call).Subject;
        if (subject == "1") Short = stream;
        else Long = stream;
        return $"{subject}:{call.Metadata?[0].Value}";
    }

    public async IAsyncEnumerable<string> ChildAsync(SharpLinkParentDeadline parent = default,
        SharpLinkCallContextValue call = default)
    {
        Interlocked.Increment(ref StreamEntries);
        await Task.Yield();
        yield return $"{SharpLinkAuthorization.GetRequiredAuthentication(call).Subject}:{call.Metadata?[0].Value}";
    }
}
