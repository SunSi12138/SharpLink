using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    private sealed class GatewayCallbackProbe(CancellationToken guard) : IJsonQuotaProbe, IAsyncDisposable
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<int> Observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals;

        public async ValueTask<int> Hold(int id, CancellationToken cancellationToken)
        {
            // Leave the registration on the call token. The handler exits while
            // the callback is still using this instance, as in a native call.
            cancellationToken.Register(() =>
            {
                Cancelling.TrySetResult();
                Resume.Task.Wait(guard);
                Observed.TrySetResult(Volatile.Read(ref Disposals));
            });
            Entered.TrySetResult();
            await Cancelling.Task.WaitAsync(guard);
            cancellationToken.ThrowIfCancellationRequested();
            return id;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            return default;
        }
    }

    private sealed class GatewayReplacementProbe : IJsonQuotaProbe
    {
        public ValueTask<int> Hold(int id, CancellationToken cancellationToken) => new(id);
    }

    [Test]
    [Arguments(RpcLifetime.Call)]
    [Arguments(RpcLifetime.Session)]
    [Arguments(RpcLifetime.Singleton)]
    public async Task GatewayServiceRetainsItsRunningCancellationCallbackAfterHandlerExit(RpcLifetime lifetime)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var old = new GatewayCallbackProbe(ct);
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await node.UpdateAdmissionAsync(new(1, 1, 1, 1), cancellationToken: ct);
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(
            _ => old, lifetime, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService(service, "json");
        gateway.RegisterService<IJsonGateway>(new JsonGateway());

        const string hold = """{"jsonrpc":"2.0","id":8,"method":"IJsonQuotaProbe.Hold","params":[42]}""";
        var pending = CallAsync(gateway, hold);
        Retirement retired;
        try
        {
            await old.Entered.Task.WaitAsync(ct);
            Check(Error(await CallAsync(gateway, Add)) == -32004);
            retired = (await service.ReplaceServiceAsync(new GatewayReplacementProbe(), cancellationToken: ct)).Retirement;
            Check(!await retired.DrainAsync(TimeSpan.Zero, ct));
            Check(Error(await pending.WaitAsync(ct)) == -32001);
            await old.Cancelling.Task.WaitAsync(ct);

            // Add uses the gateway's only permit but no Node service. Its
            // success proves detached execution exited before we inspect the
            // independent Node lease, without sleeping to guess that point.
            await CheckAdmissionReleasedAsync(gateway, ct);
            Check(retired.RemainingCalls == 1 && !retired.WhenReleased.IsCompleted && old.Disposals == 0);
            if (lifetime == RpcLifetime.Call)
            {
                Check(node.AdmissionSnapshot.Active == 1);
                Check(Error(await CallAsync(gateway, hold)) == -32004 && node.AdmissionRejections.Node == 1);
            }
            else
            {
                Check(node.AdmissionSnapshot.Active == 0);
                Check((await CallAsync(gateway, hold)).GetProperty("result").GetInt32() == 42);
            }
        }
        finally { old.Resume.TrySetResult(); }

        await retired.WaitAsync(ct);
        Check(await old.Observed.Task.WaitAsync(ct) == 0 && old.Disposals == 1);
        Check(retired.RemainingCalls == 0 && retired.ReferencesReleased && node.AdmissionSnapshot == default);
        Check((await CallAsync(gateway, hold)).GetProperty("result").GetInt32() == 42);
    }
}
