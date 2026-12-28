using System.Collections.Concurrent;

namespace SharpLink.IntegrationTests;

public sealed partial class GlobalUnaryInterceptorTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task PayloadHooksWorkOnEitherEndWithoutAnAroundInterceptor(bool sharedMemory, bool serverOnly)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var service = new PayloadHookProbe();
        var request = new RequestDelta(10);
        var response = new ResponseDelta(100);
        var sb = SharpLinkServerBuilder.Create().ReplaceService<IPayloadHookProbe>(service);
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout();
        if (serverOnly)
            sb.AddInterceptor(SharpLinkInterceptorRegistration.Request(request)).AddInterceptor(SharpLinkInterceptorRegistration.Response(response));
        else
            cb.AddInterceptor(SharpLinkInterceptorRegistration.Request(request)).AddInterceptor(SharpLinkInterceptorRegistration.Response(response));
        ConnectTransports(sb, cb, sharedMemory);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<IPayloadHookProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        Check(await proxy.Service.EchoAsync(3) == 113, "request and result keep their int type");
        Check(await proxy.Service.ByteAsync(4) == 114, "a real byte response is not an acknowledgement");
        await proxy.Service.AckAsync(5);
        Check(service.LastAcknowledged == 15, "an ACK can still have a transformed request payload");
        try
        {
            _ = await proxy.Service.FailAsync(6);
            throw new InvalidOperationException("expected the service fault");
        }
        catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.InvalidArgument) { }

        Check(request.Hits == 4 && response.Hits == 2,
            "request hooks see all four requests; response hooks see neither ACK nor fault");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MixedGlobalHooksWrapInOrderAndKeepThePendingResponseContext(bool sharedMemory)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var events = new ConcurrentQueue<string>();
        var ambient = new AsyncLocal<string?>();
        var source = new PendingReply();
        var service = new PayloadHookProbe
        {
            Reply = value =>
            {
                Check(value == 13 && ambient.Value == "server", "both request transforms precede the handler");
                events.Enqueue("handler");
                return source.Start();
            }
        };
        var sb = SharpLinkServerBuilder.Create()
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("hooks")))))
            .ReplaceService<IPayloadHookProbe>(service)
            .AddInterceptor(SharpLinkInterceptorRegistration.Response(new ResponseDelta(1000, () => events.Enqueue("s.outer"))))
            .AddInterceptor(SharpLinkInterceptorRegistration.Request(new RequestDelta(2, () => events.Enqueue("s.request"))))
            .AddInterceptor(new TracedAround("server", ambient, events, expectedSubject: "hooks"))
            .AddInterceptor(SharpLinkInterceptorRegistration.Response(new ResponseDelta(10, () =>
            {
                Check(ambient.Value == "server", "pending Server response keeps its entry context");
                events.Enqueue("s.inner");
            })))
            .AddInterceptor(new InnerAround(events));
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 })))
            .AddInterceptor(SharpLinkInterceptorRegistration.Response(new ResponseDelta(10000, () =>
            {
                Check(ambient.Value == "caller", "outer Client response does not inherit the inner ambient change");
                events.Enqueue("c.outer");
            })))
            .AddInterceptor(SharpLinkInterceptorRegistration.Request(new RequestDelta(1, () => events.Enqueue("c.request"))))
            .AddInterceptor(new TracedAround("client", ambient, events))
            .AddInterceptor(SharpLinkInterceptorRegistration.Response(new ResponseDelta(10, () =>
            {
                Check(ambient.Value == "client", "pending Client response keeps its entry context");
                events.Enqueue("c.inner");
            })));
        ConnectTransports(sb, cb, sharedMemory);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<IPayloadHookProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        ambient.Value = "caller";
        var pending = proxy.Service.EchoAsync(10);
        try
        {
            await source.Registered.Task.WaitAsync(guard.Token);
            Check(!pending.IsCompleted && ambient.Value == "caller", "the real handler is pending without leaking context");
            Check(events.SequenceEqual(["c.request", "client.in", "s.request", "server.in", "s.innermost", "handler"]),
                "registered request/around stages enter in order, response hooks still have not run");
        }
        finally { source.Complete(13); }

        Check(await pending.AsTask().WaitAsync(guard.Token) == 11233 && source.Consumptions == 1,
            "both ends transform one real pending result");
        Check(events.SequenceEqual(["c.request", "client.in", "s.request", "server.in", "s.innermost", "handler",
            "s.inner", "server.out", "s.outer", "c.inner", "client.out", "c.outer"]),
            "response hooks unwind in reverse registration order across both peers");

        events.Clear();
        Check(await proxy.Service.EchoAsync(-500) == 10007, "an outer response hook can transform a successful local result");
        Check(events.SequenceEqual(["c.request", "client.in", "c.outer"]), "short circuit does not enter inner hooks or the Server");

        events.Clear();
        server.TryReplaceInterceptors([new DenyInvocation()]).RequirePublished();
        try
        {
            _ = await proxy.Service.EchoAsync(10);
            throw new InvalidOperationException("expected authorization to reject");
        }
        catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.AuthorizationDenied) { }
        Check(events.SequenceEqual(["c.request", "client.in"]), "replacing the chain atomically removes its old registrations");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LatePhysicalSuccessDrainsWithoutCallingTheResponseHook(bool deadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var source = new PendingReply();
        var response = new ResponseDelta(100);
        var physical = new ObservePhysicalReply();
        var sb = SharpLinkServerBuilder.Create().ReplaceService<IPayloadHookProbe>(new PayloadHookProbe
        {
            Reply = _ => throw new InvalidOperationException("the local pending interceptor does not dispatch")
        });
        var cb = SharpLinkClientBuilder.Create()
            .AddInterceptor(physical).AddInterceptor(SharpLinkInterceptorRegistration.Response(response)).AddInterceptor(new LocalPendingHook(source));
        if (deadline)
            cb.UseRequestTimeout(TimeSpan.FromMilliseconds(400));
        else
            cb.DisableRequestTimeout();
        ConnectTransports(sb, cb, sharedMemory: true);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<IPayloadHookProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        var reply = proxy.Service.EchoAsync(1, deadline ? default : caller.Token).AsTask();
        try
        {
            await source.Registered.Task.WaitAsync(guard.Token);
            Check(!reply.IsCompleted, "the local source really suspends");
            if (!deadline)
                caller.Cancel();
            try
            {
                _ = await reply.WaitAsync(guard.Token);
                throw new InvalidOperationException("the logical wait did not stop");
            }
            catch (SharpLinkException failure) when (deadline && failure.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            catch (OperationCanceledException failure) when (!deadline && failure.CancellationToken == caller.Token) { }
            Check(!physical.Reply.Task.IsCompleted, "logical stop does not drain the held source");
        }
        finally { source.Complete(17); }

        Check(await physical.Reply.Task.WaitAsync(guard.Token) == 17 &&
            source.Consumptions == 1 && response.Hits == 0, "the late result drains once without a success callback");
    }

    private sealed class RequestDelta(int delta, Action? report = null) : ISharpLinkInterceptor
    {
        private int _hits;
        internal int Hits => Volatile.Read(ref _hits);

        public TRequest OnRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context)
        {
            Check(context.Method.Kind == RpcMethodKind.Unary, "only Unary enters request hooks");
            Interlocked.Increment(ref _hits);
            report?.Invoke();
            return AddToScalar(request, delta);
        }
    }

    private sealed class ResponseDelta(int delta, Action? report = null) : ISharpLinkInterceptor
    {
        private int _hits;
        internal int Hits => Volatile.Read(ref _hits);

        public TResponse OnResponse<TResponse>(TResponse response, SharpLinkUnaryCallContext context)
        {
            Check(context.Method.HasResponsePayload, "only an actual response payload enters response hooks");
            Interlocked.Increment(ref _hits);
            report?.Invoke();
            return AddToScalar(response, delta);
        }
    }

    private sealed class TracedAround(string role, AsyncLocal<string?> ambient, ConcurrentQueue<string> events,
        string? expectedSubject = null) : ISharpLinkInterceptor
    {
        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Check(context.Call.Authentication?.Subject == expectedSubject, "around sees the original call identity");
            events.Enqueue(role + ".in");
            if (role == "client" && typeof(TRequest) == typeof(int) && Unsafe.As<TRequest, int>(ref request) == -499)
                return AddToScalar(default(TResponse)!, 7);
            ambient.Value = role;
            var value = await next.InvokeAsync(request).ConfigureAwait(false);
            Check(ambient.Value == role, "around observes the same ambient after suspension");
            events.Enqueue(role + ".out");
            return AddToScalar(value, 100);
        }
    }

    private sealed class InnerAround(ConcurrentQueue<string> events) : ISharpLinkInterceptor
    {
        ValueTask<TResponse> ISharpLinkInterceptor.InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            events.Enqueue("s.innermost");
            return next.InvokeAsync(request);
        }
    }

    private sealed class LocalPendingHook(PendingReply source) : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Check(typeof(TResponse) == typeof(int), "the fixture uses an int reply");
            var held = source.Start();
            return Unsafe.As<ValueTask<int>, ValueTask<TResponse>>(ref held);
        }
    }

    private sealed class ObservePhysicalReply : ISharpLinkInterceptor
    {
        internal TaskCompletionSource<int> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var result = await next.InvokeAsync(request).ConfigureAwait(false);
            Check(typeof(TResponse) == typeof(int), "the fixture uses an int reply");
            Reply.TrySetResult(Unsafe.As<TResponse, int>(ref result));
            return result;
        }
    }

    private static T AddToScalar<T>(T value, int delta)
    {
        if (typeof(T) == typeof(int))
            Unsafe.As<T, int>(ref value) += delta;
        else if (typeof(T) == typeof(byte))
            Unsafe.As<T, byte>(ref value) += checked((byte)delta);
        else
            throw new InvalidOperationException("unexpected fixture payload");
        return value;
    }
}

[RpcContract]
public interface IPayloadHookProbe : IService
{
    ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken = default);
    ValueTask<byte> ByteAsync(byte value, CancellationToken cancellationToken = default);
    ValueTask AckAsync(int value, CancellationToken cancellationToken = default);
    ValueTask<int> FailAsync(int value, CancellationToken cancellationToken = default);
}

public sealed class PayloadHookProbe : IPayloadHookProbe
{
    internal Func<int, ValueTask<int>>? Reply { get; init; }
    internal int LastAcknowledged { get; private set; }

    public ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken = default)
        => Reply?.Invoke(value) ?? ValueTask.FromResult(value);

    public ValueTask<byte> ByteAsync(byte value, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(value);

    public ValueTask AckAsync(int value, CancellationToken cancellationToken = default)
    {
        LastAcknowledged = value;
        return ValueTask.CompletedTask;
    }

    public ValueTask<int> FailAsync(int value, CancellationToken cancellationToken = default)
        => throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "fixture fault");
}
