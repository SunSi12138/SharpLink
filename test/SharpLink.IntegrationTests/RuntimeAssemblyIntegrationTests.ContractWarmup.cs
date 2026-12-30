namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(1)]
    [Arguments(2)]
    public async Task GroupWarmupFollowsTheReplacementOfAPinnedConnection(int poolSize)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var second = PluginBundle.Load($"warmup-pool-{poolSize}");
        await using var harness = await DynamicHarness.CreateAsync(configureClient: builder => builder
            .DisableImplicitContractBinding()
            .UseReconnectPolicy(new SharpLinkReconnectPolicy(TimeSpan.FromMilliseconds(10),
                TimeSpan.FromMilliseconds(10), 1, 1, 1, TimeSpan.Zero))
            .UseConnectionPool(pool => pool.MinConnections = pool.MaxConnections = poolSize));
        var client = (SharpLinkClient)harness.Client;
        Ensure(client.RegisterAssembly(second.ContractAssembly).Succeeded, "declare B locally");
        await WaitForNStudyAsync(() => client.ReadyConnectionCount == poolSize, ct);
        var registry = GetClientAssemblyRegistry(client).CaptureProxySnapshot();
        var firstCell = registry[typeof(IShutdownCleanupProbe)].ContractPreparationState.Get();
        var secondCell = registry[second.ContractType].ContractPreparationState.Get();
        var warmup = client.WaitForContractsReadyAsync([typeof(IShutdownCleanupProbe), second.ContractType],
            TimeSpan.FromSeconds(15), ct).AsTask();
        await WaitForNStudyAsync(() => Volatile.Read(ref firstCell.Ready)?.HasLiveRoute() == true, ct);
        var first = Volatile.Read(ref firstCell.Ready)!;
        Ensure(first.TryGetReadyPinnedConnection(out var old), "A pinned the first ready session");
        old.Session.NotifyDisconnected();
        await WaitForNStudyAsync(() =>
        {
            var connections = client.GetVersionConnections();
            return connections.Count == poolSize && connections.All(item =>
                item.TryGetConnection(out var current) && !ReferenceEquals(current, old));
        }, ct);
        Ensure(!warmup.IsCompleted, "B is still absent after restoring the pool");
        Ensure(harness.Server.RegisterAssembly(second.ContractAssembly).Succeeded &&
            harness.Server.RegisterAssembly(second.ServiceAssembly).Succeeded, "publish B to the replacement pool");
        await warmup.WaitAsync(ct);
        Ensure(!first.HasLiveRoute() &&
            Volatile.Read(ref firstCell.Ready)?.HasLiveRoute() == true &&
            Volatile.Read(ref secondCell.Ready)?.HasLiveRoute() == true,
            "both pinned routes are available on the current pool, even when its size is unchanged");
    }

    [Test]
    [NotInParallel]
    [Arguments("restore")]
    [Arguments("deadline")]
    [Arguments("local")]
    [Arguments("retire")]
    public async Task GroupWarmupRechecksEarlierGrantsWhenTheLastServiceArrives(string change)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new SharpLink.UnitTests.Runtime.ManualTimeProvider();
        using var first = PluginBundle.Load($"warmup-a-{change}");
        var directory = GetProjectOutputDirectory("SharpLink.CodecPublicationDrainProvider");
        var path = Path.Combine(directory, "SharpLink.CodecPublicationDrainProvider.dll");
        var local = new PluginLoadContext($"warmup-b-client-{change}", directory);
        var remote = new PluginLoadContext($"warmup-b-server-{change}", directory);
        try
        {
            var second = local.LoadFromAssemblyPath(path);
            var secondType = FeedType(second, "IDrainService");
            await using var harness = await DynamicHarness.CreateAsync(clientTimeProvider: clock,
                configureClient: static builder => builder.DisableImplicitContractBinding());
            var client = (SharpLinkClient)harness.Client;
            await RegisterAllAsync(harness, first);
            Ensure(client.RegisterAssembly(second).Succeeded, "register the second local contract");
            var session = NStudyClientSession(client);
            var registry = GetClientAssemblyRegistry(client);
            var firstId = registry.CaptureProxySnapshot()[first.ContractType].Descriptor.ContractId;
            var firstCell = registry.CaptureProxySnapshot()[first.ContractType].ContractPreparationState.Get();
            var secondCell = registry.CaptureProxySnapshot()[secondType].ContractPreparationState.Get();
            var warmup = client.WaitForContractsReadyAsync([first.ContractType, secondType],
                TimeSpan.FromMilliseconds(100), ct).AsTask();
            await WaitForNStudyAsync(() => Volatile.Read(ref firstCell.Ready)?.HasLiveRoute() == true, ct);
            var original = session.CapturePreparedRoute(firstId);
            Ensure(!warmup.IsCompleted && session.PreparedBindingCount == 1, "only A was available");
            clock.Advance(TimeSpan.FromMilliseconds(70));

            if (change == "local")
            {
                Ensure((await client.UnregisterAssemblyAsync(first.ContractAssembly, TimeSpan.FromSeconds(3), ct))
                    .ReferencesReleased, "remove A locally while B is missing");
            }
            else
            {
                if (change == "retire")
                    Ensure(await client.ReleasePreparedContractAsync(firstId, ct), "retire only the grant for A");
                else
                    Ensure((await harness.Server.UnregisterAssemblyAsync(first.ServiceAssembly, TimeSpan.FromSeconds(3), ct))
                        .ReferencesReleased, "withdraw service A before publishing B");
                await WaitForNStudyAsync(() => !original.IsOpenOn(session), ct);
            }

            Ensure(harness.Server.RegisterAssembly(remote.LoadFromAssemblyPath(path)).Succeeded, "publish B");
            await WaitForNStudyAsync(() => Volatile.Read(ref secondCell.Ready)?.HasLiveRoute() == true, ct);
            if (change == "deadline")
            {
                clock.Advance(TimeSpan.FromMilliseconds(30));
                try
                {
                    await warmup.WaitAsync(ct);
                    throw new InvalidOperationException("A and B were never available together.");
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
                Ensure(session.PreparedBindingCount == 1 && session.ContractBindOperationForDiagnostics == 2,
                    "the original deadline applies and an absent A is not repeatedly bound");
                return;
            }

            if (change != "retire")
            {
                Ensure(!warmup.IsCompleted, "a retired registration or grant cannot count toward the group");
                var restored = change == "local"
                    ? client.RegisterAssembly(first.ContractAssembly)
                    : harness.Server.RegisterAssembly(first.ServiceAssembly);
                Ensure(restored.Succeeded, $"restore A: {restored.Error}");
            }
            await warmup.WaitAsync(ct);
            var current = registry.CaptureProxySnapshot()[first.ContractType].ContractPreparationState.Get();
            Ensure(Volatile.Read(ref current.Ready)?.HasLiveRoute() == true &&
                Volatile.Read(ref secondCell.Ready)?.HasLiveRoute() == true &&
                session.PreparedBindingCount == 2 && session.ContractBindOperationForDiagnostics == 3 &&
                session.CapturePreparedBinding(firstId) != original.Token,
                "both current grants are usable without binding B twice");
        }
        finally
        {
            remote.Unload();
            local.Unload();
        }
    }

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
