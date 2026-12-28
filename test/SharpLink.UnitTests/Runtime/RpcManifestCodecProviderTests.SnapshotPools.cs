using SharpLink.MultiClusterTest.Contracts;
using SharpLink.StaticCodecOwnerTest.Contracts;

namespace SharpLink.UnitTests.Runtime;

public partial class RpcManifestCodecProviderTests
{
    private sealed class Shell : IRpcSizedCodecSnapshot
    {
        internal int Rented;
    }

    private sealed class OtherSnapshotShell : IRpcSizedCodecSnapshot { }

    [Test]
    public void ActivatedSnapshotPoolShouldDropOtherShellTypesEvenWhenEmpty()
    {
        using var provider = new RpcCodecProvider(240);
        var pool = RpcGeneratedSnapshotPool.Create(provider, 16)!;
        var first = new Shell();
        pool.Return(first);
        Ensure(ReferenceEquals(pool.TryRent(), first), "The first shell did not activate the pool");
        pool.Return(new OtherSnapshotShell());
        Ensure(pool.TryRent() is null, "An empty slot accepted a shell of another type");
        pool.Return(first);
        Ensure(ReferenceEquals(pool.TryRent(), first), "A rejected shell disabled reuse");
    }

    [Test]
    public void SnapshotBudgetShouldBeSharedAcrossOwnersAndRefundedAtRetirement()
    {
        const int bytes = 128 + 64 + 32 + 16;
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.MaxPooledDtoSnapshotBytes = bytes)
            .Build(includeGeneratedAssemblyCatalog: false);
        var a = context.PrepareGeneratedManifest(new ContractCodecManifest(
            typeof(IContractA).Assembly, new NamedContractCodec("A"), "contract-a"));
        var b = context.PrepareGeneratedManifest(new ContractCodecManifest(
            typeof(IOrdersContract).Assembly, new NamedContractCodec("B"), "contract-b"));
        context.AdoptGeneratedManifest(a);
        context.AdoptGeneratedManifest(b);
        var first = RpcGeneratedSnapshotPool.Create(RpcGeneratedCodecResolver.GetProvider(a), 16)!;
        var second = RpcGeneratedSnapshotPool.Create(RpcGeneratedCodecResolver.GetProvider(b), 16)!;
        var root = RpcGeneratedSnapshotPool.Create(context.Codecs, 16)!;
        var oversized = RpcGeneratedSnapshotPool.Create(context.Codecs, int.MaxValue)!;
        oversized.Return(new Shell());
        Ensure(oversized.TryRent() is null, "A large inline payload must not wrap the charge");

        var shell = new Shell();
        first.Return(shell);
        first.Return(new Shell());
        second.Return(new Shell());
        root.Return(new Shell());
        Ensure(second.TryRent() is null && root.TryRent() is null, "A second owner bypassed the budget");
        Ensure(ReferenceEquals(first.TryRent(), shell) && first.TryRent() is null,
            "Only the first shell fits in this context");
        // Keep the lease live as the owner retires. Returning it later cannot reopen the pool.
        context.ReleaseGeneratedManifest(a);
        first.Return(shell);
        Ensure(first.TryRent() is null, "A late return reopened a retired pool");
        second.Return(shell);
        Ensure(ReferenceEquals(second.TryRent(), shell), "Retirement failed to refund the shared charge");
        second.Return(shell);
        context.ReleaseGeneratedManifest(b);
        Ensure(second.TryRent() is null, "Released owner kept its idle storage");
        root.Return(shell);
        Ensure(ReferenceEquals(root.TryRent(), shell), "The root did not receive the refunded budget");
    }

    [Test]
    public void SnapshotBudgetShouldAdmitOnlyOneConcurrentReservationAndIsolateContexts()
    {
        using var provider = new RpcCodecProvider(240);
        using var other = new RpcCodecProvider(240);
        var pools = new RpcGeneratedSnapshotPool[64];
        Parallel.For(0, pools.Length, i =>
        {
            pools[i] = RpcGeneratedSnapshotPool.Create(provider, 16)!;
            pools[i].Return(new Shell());
        });
        var count = 0;
        foreach (var pool in pools)
            if (pool.TryRent() is not null)
                count++;
        Ensure(count == 1, "Concurrent activation exceeded the shared byte budget");
        var independent = RpcGeneratedSnapshotPool.Create(other, 16)!;
        independent.Return(new Shell());
        Ensure(independent.TryRent() is not null, "An independent context inherited a full budget");
    }

    [Test]
    [Arguments(239, 0)]
    [Arguments(240, 1)]
    [Arguments(463, 2)]
    [Arguments(464, 3)]
    [Arguments(1024, 8)]
    public void PaddedSlotsShouldChargeFullElementsAndRecycleAcrossThreads(int bytes, int expected)
    {
        using var provider = new RpcCodecProvider(bytes);
        var pool = RpcGeneratedSnapshotPool.Create(provider, 16)!;
        var offered = new HashSet<IRpcSizedCodecSnapshot>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < 10; i++)
        {
            var shell = new Shell();
            offered.Add(shell);
            pool.Return(shell);
        }
        var rented = new List<IRpcSizedCodecSnapshot>();
        var worker = new Thread(() =>
        {
            while (pool.TryRent() is { } shell)
                rented.Add(shell);
        });
        worker.Start();
        Ensure(worker.Join(TimeSpan.FromSeconds(5)), "Cross-thread rent did not finish");
        Ensure(rented.Count == expected, "Partial budget or fallback scan lost a slot");
        foreach (var shell in rented)
            Ensure(offered.Remove(shell), "Unexpected or duplicate shell");
    }

    [Test]
    public void ConcurrentSnapshotLeasesShouldHaveExclusiveOwnershipAndBoundedIdleStorage()
    {
        using var provider = new RpcCodecProvider();
        var pool = RpcGeneratedSnapshotPool.Create(provider, 16)!;
        for (var i = 0; i < 12; i++)
            pool.Return(new Shell());
        Parallel.For(0, 4096, _ =>
        {
            var lease = (Shell?)pool.TryRent() ?? new Shell();
            Ensure(Interlocked.Exchange(ref lease.Rented, 1) == 0, "Duplicate concurrent lease");
            Volatile.Write(ref lease.Rented, 0);
            pool.Return(lease);
        });
        var shells = new HashSet<IRpcSizedCodecSnapshot>(ReferenceEqualityComparer.Instance);
        while (pool.TryRent() is { } shell)
            Ensure(shells.Add(shell), "Duplicate idle lease");
        Ensure(shells.Count is > 0 and <= 8, "Unexpected idle count under contention");
        for (var i = 0; i < 12; i++)
            pool.Return(new Shell());
        for (var i = 0; i < 8; i++)
            Ensure(pool.TryRent() is not null, "The codec did not reuse a full burst");
        Ensure(pool.TryRent() is null, "The codec exceeded eight idle shells");
    }

    [Test]
    public void ConcurrentActivationAndRetirementShouldNotLeakOrRepublishStorage()
    {
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.MaxPooledDtoSnapshotBytes = 240)
            .Build(includeGeneratedAssemblyCatalog: false);
        for (var i = 0; i < 32; i++)
        {
            var owner = context.PrepareGeneratedManifest(new NoRouteManifest(typeof(IContractA).Assembly));
            var pool = RpcGeneratedSnapshotPool.Create(RpcGeneratedCodecResolver.GetProvider(owner), 16)!;
            Parallel.Invoke(() => pool.Return(new Shell()), () => context.ReleaseGeneratedManifest(owner));
            pool.Return(new Shell());
            Ensure(pool.TryRent() is null, "A retired owner published a late snapshot");
        }
        var root = RpcGeneratedSnapshotPool.Create(context.Codecs, 16)!;
        root.Return(new Shell());
        Ensure(root.TryRent() is not null, "Retirement leaked the only reservation");
    }

    [Test]
    public void NegativeSnapshotBudgetShouldBeRejectedByTheBuilder()
    {
        try
        {
            using var context = new SharpLinkRuntimeContextBuilder()
                .Configure(options => options.MaxPooledDtoSnapshotBytes = -1)
                .Build(includeGeneratedAssemblyCatalog: false);
        }
        catch (ArgumentOutOfRangeException error)
            when (error.ParamName == nameof(SharpLinkRuntimeOptions.MaxPooledDtoSnapshotBytes))
        {
            return;
        }
        throw new InvalidOperationException("A negative snapshot budget was accepted");
    }
}
