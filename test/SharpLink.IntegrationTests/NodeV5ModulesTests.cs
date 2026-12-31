using System.Runtime.Loader;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [NotInParallel]
    public async Task DynamicCodecGraphHasIndependentReferencesAndDoesNotEscapeIntoTheSharedRuntime()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        await using var first = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).Build();
        await using var second = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).Build();
        var weak = await ExerciseCodecImports(first, second);
        for (var attempt = 0; attempt < 20 && weak.IsAlive; ++attempt)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }
        Check(!weak.IsAlive, "A released private codec graph remained rooted by the node.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExerciseCodecImports(SharpLinkNode first, SharpLinkNode second)
    {
        var directory = BuildPaths.Output("SharpLink.ReferencedCodecConsumer");
        var load = new AssemblyLoadContext("node-v5-codecs", true);
        try
        {
            var provider = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecProvider.dll"));
            var consumer = load.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecConsumer.dll"));
            var payload = provider.GetType("SharpLink.ReferencedCodecProvider.Payload", throwOnError: true)!;
            await using var one = await first.ImportModuleAsync(provider);
            await using var two = await first.ImportModuleAsync(provider);
            await using var other = await second.ImportModuleAsync(provider);
            Check(one.ReferenceCount == 2 && other.ReferenceCount == 1, "Node-local module identity lost.");
            await using var dependent = await first.ImportModuleAsync(consumer);
            Check(two.ReferenceCount == 3, "Dependent did not reserve the exact provider.");
            await one.DisposeAsync();
            await other.DisposeAsync();
            Check(two.ReferenceCount == 2, "Unrelated release revoked a provider.");
            Check(!first.RuntimeContext.CreateGeneratedCodecSnapshot().ContainsKey(payload), "Dynamic codec escaped into the runtime.");
            await dependent.DisposeAsync();
            Check(two.ReferenceCount == 1, "Consumer retained a dependency after release.");
            await two.DisposeAsync();
            await using var isolated = await first.ImportModuleAsync(consumer);
            Check(isolated.ReferenceCount == 1, "Cold graph resolution depended on a prior import.");
            return new WeakReference(load);
        }
        finally { load.Unload(); }
    }
}
