using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    [Arguments(11)]
    [Arguments(12)]
    public async Task PendingPromotionRecoveryDoesNotPinTheDrainedPlugin(int drop)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var wire = new RecoveryWire { Initiator = 1, DropOperation = drop };
        var verifier = RolloutIdentity("shop", "deploy");
        RpcRollout? approved = null;
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        await using var server = SharpLinkNode.CreateBuilder().UseServiceProvider(provider)
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier)
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .Authenticate("hub", verifier)
            .AllowCoordinatedPromotion("hub", (_, _, _) => ValueTask.FromResult(approved)).Build();
        var directory = BuildPaths.Output("SharpLink.DynamicServices");
        using var shared = new ModuleLoadContext();
        var contracts = shared.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Contracts.dll"));
        using var replacement = new ModuleLoadContext(contracts);
        var candidate = replacement.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.DynamicPlugin.Services.dll"));
        await using var caller = await client.ImportModuleAsync(contracts, ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        approved = await callback.StageServiceAsync(new Counter(22), cancellationToken: ct);
        var id = callback.LastChange.AffectedContracts.Single();
        var before = callback.GetPrimaryGeneration(id);
        var target = approved.GetCandidateGeneration(id);

        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);
        await using var sibling = await client.OpenSessionAsync("hub", ct);
        await using var accepted = await wire.Accepted.Reader.ReadAsync(ct);
        var contract = contracts.GetType("SharpLink.DynamicPlugin.IDynamicPluginService", true)!;
        var (owner, result, weak) = await RetireCoordinatedPluginAsync(server, incoming, sibling, contract, candidate, ct);
        await using var group = owner;
        await Task.WhenAll(incoming.Completion, outgoing.Completion).WaitAsync(ct);
        var pending = server.PendingRecovery(accepted).Single();
        Check(wire.Dropped == 1 && pending.Local.Operation == result.OperationId &&
            pending.Local.Registration == group.RegistrationId && pending.Remote.Registration == callback.RegistrationId &&
            pending.Remote.Generations.Single() == target.Generation &&
            callback.GetPrimaryGeneration(id) == (drop == 11 ? before : target),
            "The interrupted exchange lost the approved inventory or published at the wrong peer.");

        // Keep the actual receipt, pending inventory, live registration and sibling
        // connection across collection. No new handshake has consumed the proof.
        await CheckModuleCollected(weak);
        Check(wire.Checks == 0 && accepted.IsActive && sibling.IsActive &&
            server.PendingRecovery(accepted).Single().Local.Operation == pending.Local.Operation && !result.PeerReady &&
            ReferenceEquals(server.GetChange(result.Local.OperationId), result.Local) &&
            result.Local.Retirement.ReferencesReleased && group.LastChange == result.Local,
            "The local receipt or recovery obligation disappeared during retirement.");

        // A lost commit requires explicit peer publication. A lost confirmation
        // needs only the inventory exchange. Neither may load the old plugin.
        if (drop == 11)
        {
            var committed = await approved.PromoteAsync(result.Remote.Revision, ct);
            await committed.Retirement.WaitAsync(ct);
        }
        await using var next = await client.OpenSessionAsync("hub", ct);
        await using var other = await wire.Accepted.Reader.ReadAsync(ct);
        var proxy = ModuleProxy(next, contract);
        var call = (ValueTask<int>)contract.GetMethod("UnaryAsync")!.Invoke(proxy, [41, ct])!;
        var active = candidate.GetType("SharpLink.DynamicPlugin.DynamicPluginService", true)!;
        Check(wire.Checks == 1 && server.PendingRecovery(other).Length == 0 &&
            await call == 42 && (int)active.GetProperty("Created")!.GetValue(null)! == 1 &&
            await other.GetProxy<INodeV5Counter>().Add(0, ct) == 22,
            "Reconciliation failed to restore both promoted implementations.");
    }

    // Keep the plugin Assembly, Type and stream out of the collecting frame.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(RpcServiceGroup, RpcPromotionResult, WeakReference)> RetireCoordinatedPluginAsync(
        SharpLinkNode server, PeerSession coordinator, PeerSession sibling, Type contract, Assembly candidate, CancellationToken ct)
    {
        using var load = new ModuleLoadContext(contract.Assembly);
        var original = load.LoadFromAssemblyPath(candidate.Location);
        var control = original.GetType("SharpLink.DynamicPlugin.DynamicPluginService", true)!;
        var owner = await server.CreateServiceAsync(original, Expose.On("api"), ct);
        var staged = await owner.StageServiceAsync(candidate, owner.RevisionStamp, ct);
        var targets = owner.LastChange.AffectedContracts.ToDictionary(id => id, staged.GetCandidateGeneration);
        var proxy = ModuleProxy(sibling, contract);
        control.GetMethod("HoldServerOutputResource")!.Invoke(null, null);
        var stream = (IAsyncEnumerable<int>)contract.GetMethod("ServerStreamAsync")!.Invoke(proxy, [2, ct])!;
        await using var reader = stream.GetAsyncEnumerator(ct);
        RpcPromotionResult result;
        Task? tail = null;
        try
        {
            Check(await reader.MoveNextAsync() && reader.Current == 0, "The primary did not start the stream.");
            tail = ReadTailAsync();
            await ((Task)control.GetProperty("ServerOutputAwaitingItem")!.GetValue(null)!).WaitAsync(ct);
            result = await coordinator.PromoteTogetherAsync(staged, ct);
            Check(!result.PeerReady && result.RecoveryError != null && result.Local.RevisionStamp == owner.RevisionStamp &&
                targets.All(pair => owner.GetPrimaryGeneration(pair.Key) == pair.Value) &&
                server.PendingRecovery(coordinator).Single().Local.Operation == result.OperationId,
                "The plugin group did not commit locally with recovery outstanding.");
            control.GetMethod("ReleaseServerOutput")!.Invoke(null, null);
            await ((Task)control.GetProperty("ServerOutputCleanupStarted")!.GetValue(null)!).WaitAsync(ct);
            Check(!result.Local.Retirement.WhenReleased.IsCompleted && result.Local.Retirement.RemainingStreams == 1 &&
                (int)control.GetProperty("Disposed")!.GetValue(null)! == 0,
                "The old plugin retired while its output enumerator was still cleaning up.");
        }
        finally
        {
            control.GetMethod("ReleaseServerOutput")!.Invoke(null, null);
            control.GetMethod("FinishServerOutputCleanup")!.Invoke(null, null);
            if (tail != null) await tail.WaitAsync(ct);
        }
        await result.Local.Retirement.WaitAsync(ct);
        Check(result.Local.Retirement.RemainingStreams == 0 &&
            (int)control.GetProperty("ServerOutputCleanupCount")!.GetValue(null)! == 1 &&
            (int)control.GetProperty("Disposed")!.GetValue(null)! == 1,
            "The old stream and its plugin did not finish exactly once.");
        return (owner, result, new WeakReference(load));

        async Task ReadTailAsync()
        {
            Check(await reader.MoveNextAsync() && reader.Current == 1 && !await reader.MoveNextAsync(),
                "The sibling stream did not finish on its original generation.");
        }
    }
}
