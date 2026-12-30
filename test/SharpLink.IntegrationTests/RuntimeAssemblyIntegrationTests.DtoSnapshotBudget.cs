namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    public void WarmNestedSnapshotRentAndReturnShouldNotAllocate()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var sized = (IRpcSizedCodec<SnapshotParent>)context.Codecs.GetCodec<SnapshotParent>();
        var value = new SnapshotParent { Text = "parent", Child = new() { Text = "child" } };
        Exercise();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Exercise();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Ensure(allocated == 0, $"Warm nested captures allocated {allocated} bytes");

        void Exercise()
        {
            for (var i = 0; i < 1024; i++)
            {
                if (!sized.TryGetEncodedSize(value, out _, out var snapshot) || snapshot is null)
                    throw new InvalidOperationException("Missing nested snapshot");
                sized.ReleaseSnapshot(snapshot);
            }
        }
    }

    [Test, Explicit, NotInParallel]
    public async Task CollectibleSnapshotPoolShouldReleaseBudgetWhileHostStaysAlive()
    {
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.MaxPooledDtoSnapshotBytes = 240).Build();
        var host = (IRpcSizedCodec<SnapshotChild>)context.Codecs.GetCodec<SnapshotChild>();
        var tracked = ExerciseCollectibleSnapshotOwner(context, host);
        await ExpectSnapshotCollectionAsync(tracked, "collectible snapshot owner");
        Ensure(host.TryGetEncodedSize(new SnapshotChild(), out _, out var after), "Missing host size");
        host.ReleaseSnapshot(after);
        Ensure(after is not null && ReferenceEquals(SnapshotSlots(SnapshotField(host, "__snapshotPool")).Single(), after),
            "The surviving host did not receive the plugin's budget");
        GC.KeepAlive(context);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TrackedWeakReferences ExerciseCollectibleSnapshotOwner(
        SharpLinkRuntimeContext context, IRpcSizedCodec<SnapshotChild> host)
    {
        var directory = BuildPaths.Output("SharpLink.AotSmoke");
        var loader = new PluginLoadContext("snapshot-owner", directory);
        var tracked = new TrackedWeakReferences();
        try
        {
            var assembly = loader.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.AotSmoke.dll"));
            var result = SharpLinkAssemblyManifestLoader.TryLoad(assembly, out var manifest);
            Ensure(result.Succeeded, "Missing generated smoke manifest");
            var registration = context.PrepareGeneratedManifest(manifest!);
            try
            {
                context.AdoptGeneratedManifest(registration);
                var type = assembly.GetType("SharpLink.AotSmoke.ConcreteCodecSmallPayload", true)!;
                var factory = registration.Manifest.Codecs.Concat(registration.Manifest.ContractCodecs)
                    .First(candidate => candidate.TargetType == type);
                var hostProvider = RpcGeneratedCodecResolver.GetProvider(context, typeof(ISnapshotUpload).Assembly);
                Ensure(!ReferenceEquals(hostProvider, context.Codecs), "Missing host manifest provider");
                foreach (var foreign in new[] { context.Codecs, hostProvider })
                {
                    var direct = factory.Create(foreign, null);
                    var released = CaptureAndRelease(direct, type);
                    var foreignPool = SnapshotField(direct, "__snapshotPool");
                    Ensure(ReadSnapshotField(foreignPool, "_slots") is null,
                        "Direct factory use retained a plugin shell under a foreign owner");
                    tracked.Add("direct factory codec", direct);
                    tracked.Add("direct factory pool", foreignPool);
                    tracked.Add("direct factory shell", released);
                }

                // The generic definition belongs to the host, its argument to the plugin.
                var closed = typeof(HostSnapshot<>).MakeGenericType(type);
                Ensure(closed.IsCollectible && !closed.Assembly.IsCollectible,
                    "The probe needs a collectible type defined by a permanent assembly");
                var mixed = RpcGeneratedSnapshotPool.Create(hostProvider, 16)!;
                var foreignShell = (IRpcSizedCodecSnapshot)Activator.CreateInstance(closed)!;
                mixed.Return(foreignShell);
                Ensure(ReadSnapshotField(mixed, "_slots") is null, "A generic shell pinned its argument");
                tracked.Add("closed host shell", foreignShell);

                var provider = RpcGeneratedCodecResolver.GetProvider(registration);
                var get = typeof(IRpcCodecProvider).GetMethod(nameof(IRpcCodecProvider.GetCodec))!;
                var codec = get.MakeGenericMethod(type).Invoke(provider, null)!;
                var shell = CaptureAndRelease(codec, type);
                var pool = SnapshotField(codec, "__snapshotPool");
                Ensure(ReferenceEquals(SnapshotSlots(pool).Single(), shell), "Plugin did not claim the single slot");
                Ensure(host.TryGetEncodedSize(new SnapshotChild(), out _, out var blocked), "Missing host size");
                host.ReleaseSnapshot(blocked);
                Ensure(ReadSnapshotField(SnapshotField(host, "__snapshotPool"), "_slots") is null,
                    "The host and plugin charged separate budgets");
                tracked.Add("ALC", loader);
                tracked.Add("assembly", assembly);
                tracked.Add("plugin codec", codec);
                tracked.Add("plugin pool", pool);
                tracked.Add("plugin array", SnapshotField(pool, "_slots"));
                tracked.Add("plugin shell", shell);
            }
            finally
            {
                context.ReleaseGeneratedManifest(registration);
            }
            return tracked;
        }
        finally
        {
            loader.Unload();
        }

        static IRpcSizedCodecSnapshot CaptureAndRelease(object codec, Type type)
        {
            var size = codec.GetType().GetMethods().Single(method =>
                method.Name == "TryGetEncodedSize" && method.GetParameters().Length == 3);
            object?[] args = [Activator.CreateInstance(type), null, null];
            if (size.Invoke(codec, args) is not true || args[2] is not IRpcSizedCodecSnapshot shell)
                throw new InvalidOperationException("Missing plugin snapshot");
            codec.GetType().GetMethod("ReleaseSnapshot")!.Invoke(codec, [shell]);
            return shell;
        }
    }

    private sealed class HostSnapshot<T> : IRpcSizedCodecSnapshot { }

    [Test]
    [Arguments(0, 0, 0)]
    [Arguments(240, 0, 1)]
    [Arguments(1024 * 1024, 8, 8)]
    public void GeneratedNestedSnapshotsShouldClearEvenWhenThePoolDropsThem(
        int budget, int parentCount, int childCount)
    {
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.MaxPooledDtoSnapshotBytes = budget).Build();
        var codec = context.Codecs.GetCodec<SnapshotParent>();
        var sized = (IRpcSizedCodec<SnapshotParent>)codec;
        var childCodec = SnapshotField(codec, "__sizedCodec_0");
        var shells = new List<IRpcSizedCodecSnapshot>();
        var children = new List<object>();
        var input = new SnapshotParent { Text = "before", Child = new() { Text = "nested" } };
        for (var i = 0; i < 12; i++)
        {
            if (!sized.TryGetEncodedSize(input, out var bytes, out var snapshot) || snapshot is null)
                throw new InvalidOperationException("Missing generated exact size");
            shells.Add(snapshot);
            children.Add(SnapshotField(SnapshotField(snapshot, "Fields"), "__nestedSnapshot_0"));
            if (i != 0)
                continue;
            input.Text = "changed";
            input.Child.Text = "changed";
            using var writer = new PooledByteBufferWriter();
            sized.SerializeSized(input, writer, bytes, snapshot);
            var decoded = codec.Deserialize(new ReadOnlySequence<byte>(writer.WrittenMemory));
            Ensure(writer.WrittenCount == bytes && decoded is { Text: "before", Child.Text: "nested" },
                "An exact write reread the mutable DTO or changed its wire size");
        }

        foreach (var snapshot in shells)
            sized.ReleaseSnapshot(snapshot);
        foreach (var shell in shells)
            EnsureEmptySnapshot(shell);
        foreach (var child in children)
            EnsureEmptySnapshot(child);
        CheckIdle(codec, parentCount);
        CheckIdle(childCodec, childCount);

        void CheckIdle(object owner, int expected)
        {
            var pool = ReadSnapshotField(owner, "__snapshotPool");
            if (budget == 0)
            {
                Ensure(pool is null, "Disabled retention created a pool");
                return;
            }
            if (pool is null)
                throw new InvalidOperationException("Missing snapshot pool handle");
            var slots = ReadSnapshotField(pool, "_slots") is null ? null : SnapshotSlots(pool);
            Ensure((slots?.Length ?? 0) == expected &&
                (slots?.Count(static item => item is not null) ?? 0) == expected,
                "Generated pool exceeded its budget or skipped a reusable child");
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(1024 * 1024)]
    public void GeneratedSnapshotReuseShouldPreserveSingleGetterEvaluation(int budget)
    {
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.MaxPooledDtoSnapshotBytes = budget).Build();
        var provider = RpcGeneratedCodecResolver.GetProvider(context, typeof(ISnapshotUpload).Assembly);
        var sized = (IRpcSizedCodec<PreReserveSplitRuns>)provider.GetCodec<PreReserveSplitRuns>();
        IRpcSizedCodecSnapshot? previous = null;
        for (var i = 0; i < 2; i++)
        {
            var input = new PreReserveSplitRuns("test", 1, 2, null, 3, 4);
            if (!sized.TryGetEncodedSize(input, out var bytes, out var snapshot) || snapshot is null)
                throw new InvalidOperationException("Missing sized snapshot");
            try
            {
                if (previous is not null)
                    Ensure(ReferenceEquals(snapshot, previous) == (budget != 0), "Unexpected reuse policy");
                using var writer = new PooledByteBufferWriter();
                sized.SerializeSized(input, writer, bytes, snapshot);
                Ensure(input.Reads == "Text,A,B,Optional,C,D," && writer.WrittenCount == bytes,
                    "Snapshot sizing changed getter order or write length");
            }
            finally
            {
                sized.ReleaseSnapshot(snapshot);
            }
            previous = snapshot;
        }
    }
}
