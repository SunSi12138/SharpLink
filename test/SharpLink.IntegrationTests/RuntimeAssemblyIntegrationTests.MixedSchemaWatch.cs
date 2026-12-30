using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(true, true, 1)]
    [Arguments(true, false, 1)]
    [Arguments(false, true, 1)]
    [Arguments(false, true, 2)]
    [Arguments(false, false, 2)]
    public Task MixedSchemaWatchKeepsOnlyAlreadyValidatedViewsAcrossAdditiveRollout(
        bool shared, bool promote, int holdAck)
        => CheckMixedWatchAsync(shared, promote, holdAck);

    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task IndependentSchemaKeepsItsPrimaryWhenThePartnerGrantIsFull(bool stopBeforeDiscard)
        => CheckMixedWatchAsync(shared: false, promote: false, holdAck: 2, limitRoutes: true,
            stopBeforeDiscard: stopBeforeDiscard);

    private static async Task CheckMixedWatchAsync(bool shared, bool promote, int holdAck,
        bool limitRoutes = false, bool stopBeforeDiscard = true)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        using var original = PluginBundle.Load("mixed-watch-source");
        using var next = PluginBundle.Load("mixed-watch-additive", replacement: true);
        const string serviceName = "SharpLink.DynamicPlugin.RetiredConnectionService";
        original.InvokeServiceStatic(serviceName, "ReleaseDispose");
        next.InvokeServiceStatic(serviceName, "ReleaseDispose");
        next.ServiceAssembly.GetType(serviceName, true)!.GetProperty("TouchOffset")!.SetValue(null, 80);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var host).Succeeded,
            "static host");
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(original.ContractAssembly, out var source).Succeeded,
            "original declaration");
        var contract = source!.Contracts.Single(c => c.ContractType.FullName == PublishedPluginContract);
        var id = contract.ContractId;
        var acks = 0;
        var replies = new NStudyOutboundProbe(frame => frame.Header.Type == ContractBindingWire.BindAck &&
            Interlocked.Increment(ref acks) == holdAck);
        var requests = new NStudyOutboundProbe();
        var baseline = new FixedGeneratedManifestSource([host!]);
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewNStudyServer(baseline, provider);
        if (limitRoutes)
            builder.UseProtocol(options => options.MaxMethodRoutesPerConnection = 3);
        builder.UseTransport(new NStudyFenceListener(new SocketServerTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0)), replies));
        builder.EnableSchemaIntrospection(options =>
        {
            options.Allow(id);
            options.Authorize = static identity => identity.Subject == "n-validation";
        });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        RegisterSchemaPlugin(server, original);
        Ensure(server.RegisterAssembly(next.ContractAssembly).Succeeded, "register the additive contract");
        var owner = GetDynamicModule(server, next.ContractAssembly).Manifest.RpcAssemblyHash;
        await server.StartAsync(ct);
        await using var client = NewNStudyClient(shared ? new FixedGeneratedManifestSource([source!]) : baseline,
            port, null, dialer =>
            {
                dialer.UseReconnectPolicy(new SharpLinkReconnectPolicy(TimeSpan.FromMilliseconds(10),
                    TimeSpan.FromMilliseconds(10), 1, 1, 1, TimeSpan.Zero));
                if (shared)
                    typeof(SharpLinkClientBuilder).GetMethod(nameof(SharpLinkClientBuilder.RequireContract))!
                        .MakeGenericMethod(contract.ContractType).Invoke(dialer, null);
            }, factory => new NStudyFenceTransportFactory(factory, requests));
        if (!shared)
            Ensure(client.RegisterAssembly(original.ContractAssembly).Succeeded, "dynamic typed registration");
        await client.ConnectAsync(ct);
        if (!shared)
            await CreatePreparedGeneratedProxy(client, contract.ContractType).PrepareAsync(ct);
        var session = NStudyClientSession(client);
        var typed = session.CapturePreparedRoute(id);
        var document = await client.GetSchemaAsync(id, ct);
        Ensure(document.Entry.AssemblyHash != owner, "different fingerprints");
        var view = SharpLinkDynamicClient.Create(client, document);
        await view.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        Ensure(await ReadSchemaTouchAsync(view, ct) == 41, "the original view validated R1");
        var independent = session.FindSchemaRoute(id, document.Entry.AssemblyHash);
        Ensure(shared == (independent is null), "exercise the requested binding topology");
        var expected = independent ?? typed;
        var weight = new SharpLinkWeightedGenerationRouter();
        replies.StartRecording();
        client.WatchCanary(id, weight);
        try
        {
            // Complete the watch's initial inventory exchange before publishing R2.
            await WaitForNStudyAsync(() => replies.Flushed.Any(f => f.Header.Type == ContractBindingWire.InventoryReply), ct);
            Ensure((await server.StageCanaryAsync(original.ServiceAssembly, next.ServiceAssembly)).Succeeded,
                "stage a compatible R2");
            await client.WaitForRemoteContractAsync(id, owner, document.Entry.AssemblyHash, ct);
            await replies.FlushEntered.Task.WaitAsync(ct);
            Ensure((typed.Candidate is null) == (holdAck == 1) && independent?.Candidate is null,
                "the exact candidate BindAck is still held");
            requests.StartRecording();
            var inFlight = ReadSchemaTouchAsync(view, ct);
            await WaitForNStudyAsync(() => inFlight.IsCompleted ||
                requests.Flushed.Any(frame => frame.BelongsTo(expected.Acknowledgement.Routes)), ct);
            Ensure(!inFlight.IsCompleted && requests.Flushed.Count(frame =>
                    frame.BelongsTo(expected.Acknowledgement.Routes)) == 1,
                "a validated view still submits to its own R1 route during the control exchange");
            replies.Release();
            Ensure(await inFlight.WaitAsync(ct) == 41, "R1 response during negotiation");
        }
        finally { replies.Release(); }

        if (limitRoutes)
        {
            // The two single-method R1 grants and the typed R2 grant fill
            // all three slots. Even an explicit promotion cannot add a fourth.
            var operations = session.ContractBindOperationForDiagnostics;
            Ensure(typed.Candidate is not null && expected.Candidate is null &&
                   !await client.PromoteCanaryAsync(id, ct) &&
                   session.ContractBindOperationForDiagnostics == operations + 1,
                "a failed partner Bind must leave both primaries untouched");
            if (stopBeforeDiscard)
                client.WatchCanary(id, null);
        }
        else
            await WaitForNStudyAsync(() => typed.Candidate is not null && expected.Candidate is not null, ct);
        weight.CanaryWeightPercent = 100;
        Ensure(await ReadSchemaTouchAsync(view, ct) == (shared ? 81 : 41),
            "only a shared view follows the generated request policy before promotion");
        if (!limitRoutes)
            client.WatchCanary(id, null);
        await ExpectStaleDocumentAsync(SharpLinkDynamicClient.Create(client, document), ct);
        Ensure(promote ? await client.PromoteCanaryAsync(id, ct) : await client.DiscardCanaryAsync(id, ct),
            "finish the validated pair");
        Ensure(await ReadSchemaTouchAsync(view, ct) == (promote ? 81 : 41),
            "the original view retains its verified binding after the watch ends");
        if (limitRoutes)
            Ensure(ReferenceEquals(session.FindSchemaRoute(id, document.Entry.AssemblyHash), expected) &&
                   expected.Candidate is null && expected.IsOpenOn(session),
                "the view still owns only its original R1 grant");
        await ExpectStaleDocumentAsync(SharpLinkDynamicClient.Create(client, document), ct);
        session.NotifyDisconnected();
        await WaitForNStudyAsync(() => client.GetVersionConnections().Any(selector =>
            selector.TryGetConnection(out var other) && !ReferenceEquals(other.Session, session)), ct);
        await ExpectStaleDocumentAsync(view, ct);
    }

    [Test, NotInParallel]
    [Arguments(true)]
    [Arguments(false)]
    public Task LateSchemaPreparationFollowsOnlyItsOwnReceiptThroughPromotion(bool explicitPreparation)
        => WithNStudyCoordinationPeersAsync("tcp", VersionCoordinationPolicy.Manual, twoPeers: false,
            async (fixture, _, ct) =>
            {
                var (server, contracts, primary, candidate, before, after, first, _, _) = fixture;
                var (client, session, _, a, _, _, _) = first;
                var descriptor = GetDynamicModule(client, contracts.ContractAssembly).Manifest.Contracts
                    .Single(c => c.ContractId == a.Contract);
                var channel = client.CreateSchemaChannel(descriptor.ContractName, a.Contract, a.Hash, descriptor.Methods);
                var binding = (SharpLinkClient.PreparedContractSite)channel.GetType()
                    .GetField("_binding", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(channel)!;
                var api = descriptor.ProxyFactory(channel,
                    RpcGeneratedCodecResolver.GetProvider(channel.RuntimeContext, contracts.ContractType.Assembly));
                Ensure((await server.StageCanaryAsync(primary, candidate)).Succeeded &&
                       await client.PrepareCanaryAsync(a.Contract, new SharpLinkWeightedGenerationRouter(), ct),
                    "prepare the typed pair first");
                var captured = new TaskCompletionSource<ContractBindAck>(TaskCreationOptions.RunContinuationsAsynchronously);
                var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                binding.BeforePublishingPreparationForTests = (ack, token) =>
                {
                    captured.TrySetResult(ack);
                    return new(resume.Task.WaitAsync(token));
                };
                async Task FirstCallAsync()
                {
                    if (explicitPreparation)
                        await channel.PrepareAsync(TimeSpan.FromSeconds(10), ct);
                    await InvokeValueTaskAsync(api, contracts.ContractType, "NoReturnAsync", 17, ct);
                }
                var call = FirstCallAsync();
                try
                {
                    var original = await captured.Task.WaitAsync(ct);
                    Ensure(original.Target == a.Target && await client.PromoteCanaryAsync(a.Contract, ct),
                        "promote after receipt installation but before local publication");
                    var full = session.CapturePreparedRoute(a.Contract, schema: true);
                    Ensure(full.Target == session.CapturePreparedRoute(a.Contract).Target &&
                           full.Token != original.BindingId && !call.IsCompleted, "independent successor installed");
                }
                finally
                {
                    binding.BeforePublishingPreparationForTests = null;
                    resume.TrySetResult();
                }
                await call.WaitAsync(ct);
                Ensure(NStudyCount(before, "Notifications") == 0 && NStudyCount(after, "Notifications") == 17,
                    "the initial operation publishes once on the authorized R2 successor");
            });
}
