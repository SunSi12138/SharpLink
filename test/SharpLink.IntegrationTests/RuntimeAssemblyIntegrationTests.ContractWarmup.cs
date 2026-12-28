namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TypeWarmupAndFirstCallAgreeAcrossAssemblyRevisions(bool newerClient)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var local = PluginBundle.Load("warmup-client", loadService: false, replacement: newerClient);
        using var remote = PluginBundle.Load("warmup-server", replacement: !newerClient);
        await using var harness = await DynamicHarness.CreateAsync(
            configureClient: static builder => builder.DisableImplicitContractBinding());
        var client = harness.Client;
        Ensure(client.RegisterAssembly(local.ContractAssembly).Succeeded, "the client registers its generated revision");
        var proxy = CreatePreparedGeneratedProxy(client, local.ContractType);
        var session = NStudyClientSession((SharpLinkClient)client);
        var peer = NStudyServerConnection((SharpLinkServer)harness.Server);
        var localHash = GetDynamicModule(client, local.ContractAssembly).Manifest.RpcAssemblyHash;
        var warmup = client.WaitForContractsReadyAsync([local.ContractType], TimeSpan.FromSeconds(5), ct).AsTask();
        Ensure(!warmup.IsCompleted && session.ContractBindOperationForDiagnostics == 0,
            "an absent contract waits for publication without sending a Bind");

        Ensure(harness.Server.RegisterAssembly(remote.ContractAssembly).Succeeded &&
               harness.Server.RegisterAssembly(remote.ServiceAssembly).Succeeded, "the peer publishes the other revision");
        var remoteHash = GetDynamicModule(harness.Server, remote.ContractAssembly).Manifest.RpcAssemblyHash;
        Ensure(localHash != remoteHash && (local.ContractType.GetMethod("AddedAsync") is not null) == newerClient &&
               (remote.ContractType.GetMethod("AddedAsync") is not null) != newerClient,
            "the two generated contract revisions differ by a real method");
        await client.WaitForRemoteContractAsync(proxy.ContractId, remoteHash, ct);
        try
        {
            await client.WaitForRemoteContractAsync(proxy.ContractId, localHash, ct);
            throw new InvalidOperationException("Explicit fingerprint readiness accepted a different assembly.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition) { }

        ValueTask<int> CallAsync() => InvokeValueTaskAsync<int>(proxy.Service, local.ContractType, "UnaryAsync", 41, ct);
        if (!newerClient)
        {
            await warmup;
            var route = session.CapturePreparedRoute(proxy.ContractId);
            Ensure(session.ContractBindOperationForDiagnostics == 1 && peer.PreparedBindings.Snapshot() == (1, 0, 0),
                "the old client warmed its complete method set on the newer service");
            Ensure(await CallAsync() == 42 && session.ContractBindOperationForDiagnostics == 1 &&
                   ReferenceEquals(route, session.CapturePreparedRoute(proxy.ContractId)),
                "the same proxy reuses the warmed route without a second Bind");
            return;
        }

        try
        {
            await warmup;
            throw new InvalidOperationException("Warmup accepted a service missing the new method.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition) { }
        Ensure(session.ContractBindOperationForDiagnostics == 1 && session.PreparedBindingCount == 0,
            "the peer rejected the full method set during Bind");
        try
        {
            _ = await CallAsync();
            throw new InvalidOperationException("The proxy used a partial grant after failed warmup.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition) { }
        Ensure(session.ContractBindOperationForDiagnostics == 2 && session.PreparedBindingCount == 0 &&
               peer.PreparedBindings.Snapshot() == (0, 0, 0), "ordinary binding also rejects the incompatible revision");
    }

    [Test]
    [NotInParallel]
    public async Task TypeWarmupUsesItsTimeoutWhileWaitingForAnAbsentContract()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var local = PluginBundle.Load("warmup-timeout", loadService: false);
        var clock = new SharpLink.UnitTests.Runtime.ManualTimeProvider();
        await using var harness = await DynamicHarness.CreateAsync(clientTimeProvider: clock,
            configureClient: static builder => builder.DisableImplicitContractBinding());
        Ensure(harness.Client.RegisterAssembly(local.ContractAssembly).Succeeded, "client contract registered");
        var timeout = TimeSpan.FromMilliseconds(100);
        var warmup = harness.Client.WaitForContractsReadyAsync([local.ContractType], timeout, guard.Token).AsTask();
        Ensure(!warmup.IsCompleted, "readiness must wait for a remote advertisement");
        clock.Advance(timeout);
        try
        {
            await warmup;
            throw new InvalidOperationException("An absent contract unexpectedly became ready.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
        Ensure(NStudyClientSession((SharpLinkClient)harness.Client).ContractBindOperationForDiagnostics == 0,
            "timing out before publication sends no Bind");
    }
}
