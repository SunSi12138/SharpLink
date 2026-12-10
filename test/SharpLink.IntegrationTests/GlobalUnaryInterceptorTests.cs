using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

public sealed class GlobalUnaryInterceptorTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BothEndsUseOneGlobalChainForUnmarkedUnaryMethods(bool sharedMemory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clientStage = new AddInt(10, expectedSubject: null);
        var serverStage = new AddInt(100, expectedSubject: "global-unary");
        var service = new GlobalUnaryProbe();
        var serverBuilder = SharpLinkServerBuilder.Create().RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("global-unary")))))
            .ReplaceService<IGlobalUnaryProbe>(service).AddUnaryInterceptor(serverStage);
        var clientBuilder = SharpClientBuilder.Create().DisableRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 })))
            .AddUnaryInterceptor(clientStage);
        ConnectTransports(serverBuilder, clientBuilder, sharedMemory);
        await using var server = serverBuilder.Build();
        await using var client = clientBuilder.Build();
        await server.StartAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);
        var prepared = client.CreateProxy<IGlobalUnaryProbe>();
        await prepared.PrepareAsync(TimeSpan.FromSeconds(5), timeout.Token);
        var proxy = prepared.Service;

        Check(await proxy.EchoAsync(1) == 111, "the exact int request is replaced on both sides");
        Check(await proxy.SumAsync(2, 3) == 5, "multi-argument Unary keeps its declared ordering");
        await proxy.AcknowledgeAsync();
        Check(clientStage.Entries == 3 && serverStage.Entries == 3 && service.Entries == 3,
            "the same installed stages see all three methods, including an acknowledgement");

        server.ReplaceInterceptors([new DenyLegacy()]);
        try
        {
            _ = await proxy.EchoAsync(1);
            throw new InvalidOperationException("expected authorization rejection");
        }
        catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.AuthorizationDenied) { }
        Check(clientStage.Entries == 4 && serverStage.Entries == 3 && service.Entries == 3,
            "legacy authorization rejects before the server typed chain or handler");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClientStopsWaitingWhileAnInterceptorIsPending(bool useDeadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var hold = new HoldBeforeNext();
        var service = new GlobalUnaryProbe();
        var serverBuilder = SharpLinkServerBuilder.Create().ReplaceService<IGlobalUnaryProbe>(service);
        var clientBuilder = SharpClientBuilder.Create().AddUnaryInterceptor(hold);
        if (useDeadline)
            clientBuilder.UseRequestTimeout(TimeSpan.FromMilliseconds(200));
        else
            clientBuilder.DisableRequestTimeout();
        ConnectTransports(serverBuilder, clientBuilder, sharedMemory: false);
        await using var server = serverBuilder.Build();
        await using var client = clientBuilder.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var prepared = client.CreateProxy<IGlobalUnaryProbe>();
        await prepared.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        var pending = prepared.Service.EchoAsync(1, cancellationToken: caller.Token).AsTask();
        try
        {
            await hold.Entered.Task.WaitAsync(guard.Token);
            Check(!pending.IsCompleted && service.Entries == 0, "the real Client stage is pending before dispatch");
            if (!useDeadline)
                caller.Cancel();
            try
            {
                _ = await pending.WaitAsync(guard.Token);
                throw new InvalidOperationException("the logical call should have stopped");
            }
            catch (SharpLinkException error) when (useDeadline && error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            catch (OperationCanceledException error) when (!useDeadline && error.CancellationToken == caller.Token) { }
        }
        finally { hold.Release.TrySetResult(); }
        await hold.Exited.Task.WaitAsync(guard.Token);
        Check(service.Entries == 0, "a late continuation does not start a cancelled or expired RPC");
        Check(await prepared.Service.EchoAsync(3) == 3, "the prepared connection serves the next invocation");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingUnaryKeepsSingleConsumptionWhenItsLeaseIsReused(bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var source = new PendingReply();
        var capture = new CaptureFirstContinuation(verifyAmbient: true);
        var service = new GlobalUnaryProbe { FirstReply = source.Start };
        var serverBuilder = SharpLinkServerBuilder.Create()
            .ReplaceService<IGlobalUnaryProbe>(service).AddUnaryInterceptor(new CaptureFirstContinuation());
        var clientBuilder = SharpClientBuilder.Create().DisableRequestTimeout().AddUnaryInterceptor(capture);
        ConnectTransports(serverBuilder, clientBuilder, sharedMemory: false);
        await using var server = serverBuilder.Build();
        await using var client = clientBuilder.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var prepared = client.CreateProxy<IGlobalUnaryProbe>();
        await prepared.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        var pending = prepared.Service.EchoAsync(7, cancellationToken: cancel ? caller.Token : default);
        try
        {
            Check(capture.Ambient.Value == 0, "the stage does not change the caller's ambient context");
            await source.Registered.Task.WaitAsync(guard.Token);
            Check(!pending.IsCompleted, "the generated call is actually waiting on the service source");
            if (cancel)
            {
                caller.Cancel();
                try
                {
                    _ = await pending.AsTask().WaitAsync(guard.Token);
                    throw new InvalidOperationException("the caller should observe cancellation before physical exit");
                }
                catch (OperationCanceledException error) when (error.CancellationToken == caller.Token) { }
            }
        }
        finally { source.Complete(17); }
        await source.Consumed.Task.WaitAsync(guard.Token);
        Check(await capture.AmbientAfterNext.Task.WaitAsync(guard.Token) == 19,
            "the actual interceptor continuation keeps its ambient context");

        // Keep the first successful receipt unread while new calls use the same generated path.
        for (var i = 1; i <= 16; i++)
            Check(await prepared.Service.EchoAsync(i) == i, "later invocations get only their own results");
        Check(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0,
            "physical and logical cleanup do not wait for the caller to read the earlier result");
        if (!cancel)
            Check(await pending == 17, "the previous receipt remains valid after the next calls");
        Check(source.Consumptions == 1, "the original pending source is consumed once, including after cancellation");

        try
        {
            capture.InvokeOldNext!();
            throw new InvalidOperationException("a retained next handle must expire");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("continue once", StringComparison.Ordinal)) { }
    }

    private static void ConnectTransports(SharpLinkServerBuilder server, SharpClientBuilder client, bool sharedMemory)
    {
        if (sharedMemory)
        {
            var name = $"global-unary-{Guid.NewGuid():N}";
            server.UseSharedMemory(name);
            client.UseSharedMemory(name);
            return;
        }
        server.UseTcp(0, IPAddress.Loopback);
        client.UseTcp(IPAddress.Loopback.ToString(), ((IPEndPoint)server.Transport!.LocalEndPoint!).Port);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class AddInt(int offset, string? expectedSubject) : ISharpLinkUnaryInterceptor
    {
        internal int Entries;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Check(context.Call.Authentication?.Subject == expectedSubject, "original calling identity");
            Interlocked.Increment(ref Entries);
            if (typeof(TRequest) == typeof(int))
                Unsafe.As<TRequest, int>(ref request) += offset;
            else
                Check(typeof(TRequest).IsValueType, "multi-argument and empty requests remain value types");
            return next.InvokeAsync(request);
        }
    }

    private sealed class DenyLegacy : ISharpLinkServerInterceptor
    {
        public ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
            => throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Legacy authorization denied.");
    }

    private sealed class HoldBeforeNext : ISharpLinkUnaryInterceptor
    {
        private int _entered;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => Interlocked.Exchange(ref _entered, 1) == 0 ? HoldAsync(request, next) : next.InvokeAsync(request);

        private async ValueTask<TResponse> HoldAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            try { return await next.InvokeAsync(request).ConfigureAwait(false); }
            finally { Exited.TrySetResult(); }
        }
    }

    private sealed class CaptureFirstContinuation(bool verifyAmbient = false) : ISharpLinkUnaryInterceptor
    {
        internal Action? InvokeOldNext;
        internal AsyncLocal<int> Ambient { get; } = new();
        internal TaskCompletionSource<int> AmbientAfterNext { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            if (InvokeOldNext is not null)
                return next.InvokeAsync(request);
            InvokeOldNext = () => _ = next.InvokeAsync(request);
            if (!verifyAmbient)
                return next.InvokeAsync(request);
            Ambient.Value = 19;
            return ReadAmbientAsync(next.InvokeAsync(request));
        }

        private async ValueTask<T> ReadAmbientAsync<T>(ValueTask<T> pending)
        {
            try { return await pending.ConfigureAwait(false); }
            finally { AmbientAfterNext.TrySetResult(Ambient.Value); }
        }
    }

    private sealed class PendingReply : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _completion = new() { RunContinuationsAsynchronously = true };
        internal TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Consumed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Consumptions;

        internal ValueTask<int> Start() => new(this, _completion.Version);
        internal void Complete(int value) => _completion.SetResult(value);

        public ValueTaskSourceStatus GetStatus(short token) => _completion.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _completion.OnCompleted(continuation, state, token, flags);
            Registered.TrySetResult();
        }

        public int GetResult(short token)
        {
            Check(Interlocked.Increment(ref Consumptions) == 1, "pending reply was consumed twice");
            var value = _completion.GetResult(token);
            Consumed.TrySetResult();
            return value;
        }
    }
}

[RpcContract]
public interface IGlobalUnaryProbe : IService
{
    ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken = default);
    Task<int> SumAsync(int left, int right, CancellationToken cancellationToken = default);
    ValueTask AcknowledgeAsync(CancellationToken cancellationToken = default);
}

public sealed class GlobalUnaryProbe : IGlobalUnaryProbe
{
    internal int Entries;
    internal Func<ValueTask<int>>? FirstReply { get; init; }

    public ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken = default)
    {
        return Interlocked.Increment(ref Entries) == 1 && FirstReply is { } reply
            ? reply() : ValueTask.FromResult(value);
    }

    public Task<int> SumAsync(int left, int right, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Entries);
        return Task.FromResult(left + right);
    }

    public ValueTask AcknowledgeAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Entries);
        return ValueTask.CompletedTask;
    }
}
