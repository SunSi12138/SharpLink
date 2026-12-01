using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    private const int ScopedStreamBurstLength = 300;

    [Test]
    [NotInParallel]
    public async Task CollectibleGeneratedOutputReusesSegmentsAndReleasesRetiredScopeOnLiveSession()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = guard.Token;
        var directory = GetProjectOutputDirectory("SharpLink.CodecPublicationDrainProvider");
        var path = Path.Combine(directory, "SharpLink.CodecPublicationDrainProvider.dll");
        var host = new PluginLoadContext("stream-segment-owner-host", directory);
        var replacement = new PluginLoadContext("stream-segment-owner-new", directory);
        try
        {
            var hostAssembly = host.LoadFromAssemblyPath(path);
            var newAssembly = replacement.LoadFromAssemblyPath(path);
            FeedType(hostAssembly, "ReadingFeed").GetProperty("BurstLength")!.SetValue(null, ScopedStreamBurstLength);
            var loaded = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var siblingManifest);
            Ensure(loaded.Succeeded, "the sibling route has a real generated manifest");
            var siblingContract = siblingManifest!.Contracts.Single(c => c.ContractType == typeof(IShutdownCleanupProbe));
            var source = new FixedGeneratedManifestSource([siblingManifest]);
            await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
            var builder = NewNStudyServer(source, provider).UseTcp(0, IPAddress.Loopback)
                .UseRuntime(o => o.EnableCrossCallStreamSegmentPooling = true);
            var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
            await using var server = (SharpLinkServer)builder.Build();
            await using var client = NewNStudyClient(source, port, null,
                settings => settings.UseRuntime(o => o.EnableCrossCallStreamSegmentPooling = true));
            Ensure(server.RegisterAssembly(hostAssembly).Succeeded, "the server's generated burst feed registers");
            await server.StartAsync(ct);
            await client.ConnectAsync(ct);

            var session = NStudyClientSession(client);
            var (sibling, _) = await PrepareNStudySiblingAsync(client, siblingContract.ContractId, ct);
            var retired = await ExerciseCollectibleStreamSegmentScopeAsync(server, hostAssembly,
                client, directory, path, newAssembly, ct)
                .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            for (var i = 0; retired.IsAlive && i < 24; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (retired.IsAlive)
                    await Task.Delay(25, ct);
            }
            Ensure(!retired.IsAlive && ReferenceEquals(NStudyClientSession(client), session) &&
                   await sibling.TouchAsync(7, ct) == 107,
                "the retired typed cache must not pin the old ALC while the same session and sibling remain live");
        }
        finally
        {
            replacement.Unload();
            host.Unload();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExerciseCollectibleStreamSegmentScopeAsync(
        SharpLinkServer server, Assembly hostAssembly, SharpLinkClient client, string directory,
        string path, Assembly newAssembly, CancellationToken ct)
    {
        var retired = new PluginLoadContext("stream-segment-owner-old", directory);
        try
        {
            var assembly = retired.LoadFromAssemblyPath(path);
            var codec = FeedType(assembly, "FeedReadingCodec");
            Ensure(FeedType(assembly, "FeedReading").IsCollectible && client.RegisterAssembly(assembly).Succeeded,
                "the original payload and registration really are collectible");
            await VerifyCollectibleInboundSegmentScopeAsync(server, hostAssembly, client, assembly, ct);
            var scope = GetDynamicModule(client, assembly).CodecRegistration.StreamSegments
                ?? throw new InvalidOperationException("opted-in manifest must have a stream segment scope");
            var old = BuildNStudyPreparedFeed(client, assembly, "segment-owner-old");
            await old.Prepare(TimeSpan.FromSeconds(5), ct);

            var hits = scope.GetSnapshot().RentHits;
            await DrainScopedBurstAsync(old, codec, ct);
            await WaitForNStudyAsync(() => scope.GetSnapshot().RetainedSegments > 0, ct);
            Ensure(scope.GetSnapshot().RentHits == hits, "a new scope starts cold");
            await DrainScopedBurstAsync(old, codec, ct);
            await WaitForNStudyAsync(() => scope.GetSnapshot().RetainedSegments > 0, ct);
            Ensure(scope.GetSnapshot().RentHits > hits, "a second real stream rents already-cleared segments from the original scope");

            // Keep a fully buffered old call physically live while the new registration runs.
            var beforeOverlap = FeedCount(codec, "Deserialized");
            var oldReader = old.Generated(false, ct).GetAsyncEnumerator(ct);
            Task<SharpLinkAssemblyReplacementResult>? replacing = null;
            try
            {
                await PrefillScopedBurstAsync(oldReader, codec, beforeOverlap, ct);
                replacing = client.ReplaceAssemblyAsync(assembly, newAssembly, TimeSpan.FromSeconds(10), ct).AsTask();
                var newContract = FeedType(newAssembly, "IReadingFeed");
                await WaitForNStudyAsync(() => HasLocalProxyDescriptor(client, newContract), ct);
                var newScope = GetDynamicModule(client, newAssembly).CodecRegistration.StreamSegments
                    ?? throw new InvalidOperationException("opted-in manifest must have a stream segment scope");
                var current = BuildNStudyPreparedFeed(client, newAssembly, "segment-owner-new");
                await current.Prepare(TimeSpan.FromSeconds(5), ct);
                Ensure(!ReferenceEquals(scope, newScope) && newScope.GetSnapshot().RentHits == 0,
                    "new generation starts with its own cold scope");
                await DrainScopedBurstAsync(current, FeedType(newAssembly, "FeedReadingCodec"), ct);
                await WaitForNStudyAsync(() => newScope.GetSnapshot().RetainedSegments > 0, ct);
                Ensure(newScope.GetSnapshot().RentHits == 0 && !replacing.IsCompleted,
                    "new generation cannot rent old segments or release the still-live old call");
                await ReadRemainingScopedBurstAsync(oldReader, ct);
            }
            finally
            {
                await oldReader.DisposeAsync();
            }
            EnsureReplacementReleased(await replacing!.WaitAsync(ct), "the old stream cache generation drains");
            Ensure(scope.GetSnapshot() is { IsSealed: true, RetainedSegments: 0, RetainedBytes: 0 },
                "physical retirement drains the original typed buckets");
            return new WeakReference(retired);
        }
        finally
        {
            retired.Unload();
        }
    }

    private static async Task VerifyCollectibleInboundSegmentScopeAsync(SharpLinkServer server, Assembly hostAssembly,
        SharpLinkClient client, Assembly clientAssembly, CancellationToken ct)
    {
        var module = GetDynamicModule(server, hostAssembly);
        var scope = module.CodecRegistration.StreamSegments
            ?? throw new InvalidOperationException("opted-in server manifest must have a stream segment scope");
        var codec = FeedType(hostAssembly, "FeedReadingCodec");
        var hold = FeedType(hostAssembly, "DeliveryUpdates").GetProperty("BeforeReconcileInput")!;
        var input = BuildNStudyTwoWay(client, clientAssembly, duplex: false, "segment-owner-input");
        await input.Prepare(TimeSpan.FromSeconds(5), ct);
        for (var round = 0; round < 2; round++)
        {
            var before = FeedCount(codec, "Deserialized");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            hold.SetValue(null, (Func<CancellationToken, Task>)(token =>
            {
                entered.TrySetResult();
                return release.Task.WaitAsync(token);
            }));
            var operation = input.Generated(ScopedBurstValues(), ct);
            try
            {
                await entered.Task.WaitAsync(ct);
                await WaitForNStudyAsync(() => FeedCount(codec, "Deserialized") == before + ScopedStreamBurstLength, ct);
            }
            finally
            {
                release.TrySetResult();
                hold.SetValue(null, null);
            }

            var reply = await operation.WaitAsync(ct);
            Ensure(reply is [var total] && total == ScopedStreamBurstLength * (ScopedStreamBurstLength - 1) / 2,
                "generated server input consumes each buffered value");
            await WaitForNStudyAsync(() => scope.GetSnapshot().RetainedSegments > 0, ct);
            Ensure((scope.GetSnapshot().RentHits > 0) == (round != 0),
                "server input growth uses the selected collectible service registration's scope");
        }

        static async IAsyncEnumerable<int> ScopedBurstValues()
        {
            await Task.CompletedTask;
            for (var i = 0; i < ScopedStreamBurstLength; i++)
                yield return i;
        }
    }

    private static async Task DrainScopedBurstAsync(NStudyPreparedFeed feed, Type codec, CancellationToken ct)
    {
        var before = FeedCount(codec, "Deserialized");
        await using var enumerator = feed.Generated(false, ct).GetAsyncEnumerator(ct);
        await PrefillScopedBurstAsync(enumerator, codec, before, ct);
        await ReadRemainingScopedBurstAsync(enumerator, ct);
    }

    private static async Task PrefillScopedBurstAsync(IAsyncEnumerator<int> enumerator, Type codec, int before, CancellationToken ct)
    {
        Ensure(await enumerator.MoveNextAsync().AsTask().WaitAsync(ct) && enumerator.Current == 10,
            "the first MoveNext starts the real generated call");
        // Keep the application consumer paused until the transport has decoded all items.
        // With one taken item, the remaining burst exceeds the existing 256-slot threshold.
        await WaitForNStudyAsync(() => FeedCount(codec, "Deserialized") == before + ScopedStreamBurstLength, ct);
    }

    private static async Task ReadRemainingScopedBurstAsync(IAsyncEnumerator<int> enumerator, CancellationToken ct)
    {
        for (var i = 1; i < ScopedStreamBurstLength; i++)
            Ensure(await enumerator.MoveNextAsync().AsTask().WaitAsync(ct) && enumerator.Current == 10 + i,
                "cache hits preserve ordered payload and byte-credit delivery");
        Ensure(!await enumerator.MoveNextAsync().AsTask().WaitAsync(ct), "the stream reaches normal EOF");
    }
}
