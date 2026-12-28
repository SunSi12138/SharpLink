using System.Net;
using System.Net.Sockets;

namespace SharpLink.IntegrationTests;

public class ServerInterceptorDeadlineReentryTests
{
    [Test]
    [NotInParallel]
    public async Task ExpiredCallShouldNotEnterLaterServerInterceptor()
    {
        var first = new PausingServerInterceptor();
        var second = new CountingServerInterceptor();
        using var serverCancellation = new CancellationTokenSource();
        var serverBuilder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2))
            .AddInterceptor(first)
            .AddInterceptor(second);
        var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        await using var server = serverBuilder.Build();
        var serverTask = Task.Run(
            () => server.RunUntilStoppedAsync(serverCancellation.Token).AsTask(),
            CancellationToken.None);
        await using var client = SharpLinkClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2))
            .UseRequestTimeout(TimeSpan.FromMilliseconds(100))
            .Build();

        try
        {
            await client.ConnectAsync(serverCancellation.Token);
            var service = await client.PrepareTestServiceAsync<IInterceptorTestService>();
            var call = service.DescribeNumberAsync(41).AsTask();

            await first.Entered.WaitAsync(TimeSpan.FromSeconds(3));
            var failure = await CaptureSharpLinkException(call);
            Ensure(failure.Code == SharpLinkErrorCode.DeadlineExceeded,
                "the client call must terminate on its resolved deadline");

            // Release the first interceptor only after the logical call is terminal. Calling
            // next is a fresh user-code re-entry and must be rejected before the second
            // interceptor can execute any side effect.
            first.Release();
            await first.Finished.WaitAsync(TimeSpan.FromSeconds(3));
            Ensure(second.EntryCount == 0,
                "a later server interceptor must not run after the call deadline terminal wins");
        }
        finally
        {
            first.Release();
            await client.DisposeAsync();
            await serverCancellation.CancelAsync();
            await server.DisposeAsync();
            await Task.WhenAny(serverTask, Task.Delay(1000, CancellationToken.None));
        }
    }

    private static async Task<SharpLinkException> CaptureSharpLinkException(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (SharpLinkException exception)
        {
            return exception;
        }
        throw new Exception("expected SharpLinkException");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class PausingServerInterceptor : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource<bool> _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _finished =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Entered => _entered.Task;
        internal Task Finished => _finished.Task;

        internal void Release() => _release.TrySetResult(true);

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            _entered.TrySetResult(true);
            await _release.Task.ConfigureAwait(false);
            try
            {
                return await next.InvokeAsync(request).ConfigureAwait(false);
            }
            finally
            {
                _finished.TrySetResult(true);
            }
        }
    }

    private sealed class CountingServerInterceptor : ISharpLinkInterceptor
    {
        private int _entryCount;

        internal int EntryCount => Volatile.Read(ref _entryCount);

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Interlocked.Increment(ref _entryCount);
            return await next.InvokeAsync(request).ConfigureAwait(false);
        }
    }
}
