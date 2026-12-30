using System.Runtime.CompilerServices;

namespace SharpLink.IntegrationTests;

public sealed partial class GlobalUnaryInterceptorTests
{
    [Test]
    [NotInParallel]
    [Arguments("fault")]
    [Arguments("cancel")]
    [Arguments("late")]
    public async Task RetainedAroundContextReleasesReplacementAfterFailedStreamOpen(string cut)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("inner opening failed");
        SharpLinkUnaryCallContext retained = default;
        WeakReference? replacement = null;
        var business = new TypedShapeProbe();
        var sb = SharpLinkServerBuilder.Create().ReplaceService<ITypedShapeProbe>(business);
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .AddInterceptor(SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(Outer))
            .AddInterceptor(SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(Replace))
            .AddInterceptor(SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(Inner))
            .AddInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>(static (item, _) => item));
        ConnectTransports(sb, cb, sharedMemory: false);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ITypedShapeProbe>(new RpcProxyOptions
        {
            Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("label", "original"))
        });
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        await using (var reader = proxy.Service.DuplexAsync(0, Items(1), caller.Token).GetAsyncEnumerator())
        {
            try
            {
                var move = reader.MoveNextAsync().AsTask();
                if (cut != "fault")
                {
                    await entered.Task.WaitAsync(guard.Token);
                    caller.Cancel();
                }
                await move.WaitAsync(guard.Token);
                throw new InvalidOperationException("A failed opening returned a stream.");
            }
            catch (InvalidOperationException error) when (cut == "fault" && ReferenceEquals(error, failure)) { }
            catch (OperationCanceledException) when (caller.IsCancellationRequested && !guard.IsCancellationRequested) { }
            finally { release.TrySetResult(); }
        }
        await exited.Task.WaitAsync(guard.Token);
        var weak = replacement ?? throw new InvalidOperationException("The replacement did not run.");
        for (var attempt = 0; attempt < 16 && weak.IsAlive; attempt++)
        {
            await Task.Delay(25, guard.Token);
            GC.Collect();
        }
        Check(!weak.IsAlive, "the retained outer context must not own an inner replacement after opening failed");
        Check(retained.Call.Metadata?[0].Value == "original" && business.DuplexStarts == 0,
            "only the original snapshot survives and no transport starts");
        GC.KeepAlive(retained);

        async ValueTask<IAsyncEnumerable<int>> Outer(int seed, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next)
        {
            retained = context;
            try { return await next.InvokeAsync(seed); }
            finally { exited.TrySetResult(); }
        }

        async ValueTask<IAsyncEnumerable<int>> Replace(int seed, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next)
        {
            if (cut == "late")
            {
                entered.TrySetResult();
                await release.Task;
            }
            return await Forward(seed, next);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        ValueTask<IAsyncEnumerable<int>> Forward(int seed, SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next)
        {
            var metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("label", "private"));
            replacement = new WeakReference(metadata);
            return next.InvokeAsync(seed, metadata);
        }

        ValueTask<IAsyncEnumerable<int>> Inner(int seed, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next)
        {
            Check(context.Call.Metadata?[0].Value == "private", "the inner stage saw the replacement");
            if (cut == "fault")
                throw failure;
            entered.TrySetResult();
            return HoldAsync();
        }

        async ValueTask<IAsyncEnumerable<int>> HoldAsync()
        {
            await release.Task;
            return Items(2);
        }
    }
}
