using System.Text;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task NativeAndGatewayCallsShareTheCurrentAdmissionPolicy(bool nativeFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = guard.Token;
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new JsonGateway { HeldLabel = release };
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .ReplaceService<IJsonGateway>(service)
            .UseAdmissionControl(static policy => policy.Global.UseConcurrency(1));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { AdmissionServer = server });
        gateway.RegisterService<IJsonGateway>(service);
        Check(Error(await PostLoopbackAsync(gateway, Add)) == -32003);
        await server.StartAsync(token);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout().Build();
        await client.ConnectAsync(token);
        var proxy = client.CreateProxy<IJsonGateway>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), token);
        var native = proxy.Service;
        var original = ((SharpLinkServer)server).CurrentAdmissionProgramForTests!;
        var holder = HoldPermitAsync();
        try
        {
            await service.Started.Task.WaitAsync(token);
            Check(original.ActiveUses > 0);
            if (nativeFirst)
            {
                var rejected = await PostLoopbackAsync(gateway, Add);
                Check(Error(rejected) == -32004);
                Check(rejected.GetProperty("error").GetProperty("data").GetProperty("detailCode").GetUInt16()
                    == SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency);
            }
            else
            {
                // Cancelling the JSON waiter does not release a non-cancellable method's physical permit.
                await gateway.HandleMessageAsync("""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":2}}"""u8.ToArray());
                await holder.WaitAsync(token);
                try
                {
                    await native.AddAsync(19, 23).AsTask().WaitAsync(token);
                    throw new InvalidOperationException("The native call bypassed the gateway's admission permit.");
                }
                catch (SharpLinkException failure)
                {
                    Check(failure.Code == SharpLinkErrorCode.ResourceExhausted &&
                        failure.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency);
                }
            }
            Check(service.AddCalls == 0);
            Check(server.UpdateAdmissionControl(static policy => policy.Global.UseConcurrency(2)).Succeeded);
            Check(original.IsRetired && !original.IsReclaimed);
            Check((await PostLoopbackAsync(gateway, Add)).GetProperty("result").GetInt32() == 42);
            Check(server.DisableAdmissionControl().Succeeded);
            Check((await PostLoopbackAsync(gateway, Add)).GetProperty("result").GetInt32() == 42);
        }
        finally
        {
            release.TrySetResult("done");
            await holder.WaitAsync(token);
        }
        while (!original.IsReclaimed) await Task.Delay(10, token);
        Check(original.DuplicateReleaseAttempts == 0);
        Check(server.EnableAdmissionControl(static policy => policy.Global.UseConcurrency(1)).Succeeded);
        await using (var forwarding = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { AdmissionServer = server }))
        {
            forwarding.RegisterProxy(proxy);
            // With a one-permit policy a duplicate acquisition would reject this upstream call.
            Check((await PostLoopbackAsync(forwarding, Add)).GetProperty("result").GetInt32() == 42);
        }
        await server.StopAsync(TimeSpan.FromSeconds(5), token);
        Check(Error(await PostLoopbackAsync(gateway, Add)) == -32003);

        async Task HoldPermitAsync()
        {
            if (nativeFirst)
                Check(await native.LabelAsync("abc", 7).AsTask().WaitAsync(token) == "done");
            else
            {
                var response = await gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(Label), token);
                Check(Error(Parse(response!)) == -32001);
            }
        }
    }
}
