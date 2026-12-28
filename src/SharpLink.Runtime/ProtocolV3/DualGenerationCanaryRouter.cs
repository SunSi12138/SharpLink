using System.Runtime.CompilerServices;

namespace SharpLink.Runtime;

/// <summary>
/// Same-session dual-generation canary router with lock-free atomic cutover, instant rollback,
/// and additive method-level compatibility verification (RFC-003 Part A, verified in Exp 3).
/// </summary>
internal sealed class DualGenerationCanaryRouter
{
    private sealed class Snapshot(RpcRouteId primary, RpcRouteId canary, int canaryWeightPercent)
    {
        public readonly RpcRouteId Primary = primary;
        public readonly RpcRouteId Canary = canary;
        public readonly int CanaryWeightPercent = canaryWeightPercent;
    }

    private readonly Lock _writeGate = new();
    private volatile Snapshot _snapshot;
    private long _counter;

    public DualGenerationCanaryRouter(RpcRouteId primaryRoute)
    {
        if (!primaryRoute.IsValid)
            throw new ArgumentOutOfRangeException(nameof(primaryRoute));
        _snapshot = new Snapshot(primaryRoute, default, 0);
    }

    public RpcRouteId PrimaryRoute => _snapshot.Primary;
    public RpcRouteId CanaryRoute => _snapshot.Canary;
    public int CanaryWeightPercent => _snapshot.CanaryWeightPercent;

    /// <summary>
    /// Updates the traffic split between <see cref="PrimaryRoute"/> (R1) and <paramref name="canaryRoute"/> (R2).
    /// </summary>
    public void SetCanarySplit(RpcRouteId canaryRoute, int canaryWeightPercent)
    {
        if (canaryWeightPercent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(canaryWeightPercent));
        if (!canaryRoute.IsValid)
            throw new ArgumentOutOfRangeException(nameof(canaryRoute));

        lock (_writeGate)
        {
            var current = _snapshot;
            if (canaryRoute == current.Primary || canaryRoute.SlotIndex == current.Primary.SlotIndex)
                throw new ArgumentException("The candidate needs a distinct live route slot.", nameof(canaryRoute));
            _snapshot = new Snapshot(current.Primary, canaryRoute, canaryWeightPercent);
        }
    }

    /// <summary>
    /// Atomically rolls all traffic back to the primary generation (0% canary) in a single volatile write.
    /// </summary>
    public void RollbackToPrimary()
    {
        lock (_writeGate)
        {
            var current = _snapshot;
            _snapshot = new Snapshot(current.Primary, current.Canary, 0);
        }
    }

    /// <summary>
    /// Promotes the canary generation to primary (100% R2) and returns the retired primary route handle
    /// so the caller can drain and release it via <see cref="RpcRouteTable{TTarget}"/>.
    /// </summary>
    public RpcRouteId PromoteCanaryToPrimary()
    {
        lock (_writeGate)
        {
            var current = _snapshot;
            if (!current.Canary.IsValid || current.CanaryWeightPercent != 100)
                throw new InvalidOperationException("Switch traffic fully to the candidate before promotion.");
            _snapshot = new Snapshot(current.Canary, default, 0);
            return current.Primary;
        }
    }

    /// <summary>
    /// Lock-free, zero-allocation hot-path route selection.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RpcRouteId SelectRoute()
    {
        var snap = _snapshot;
        return SharpLinkWeightedGenerationRouter.SelectCanary(snap.CanaryWeightPercent, ref _counter)
            ? snap.Canary : snap.Primary;
    }

    /// <summary>
    /// Verifies additive method-level compatibility (RFC-003): a newer server generation (R2) may add
    /// new methods while remaining wire-compatible with every method expected by an older client (R1),
    /// provided every requested <c>(methodId, signatureHash)</c> matches identically.
    /// </summary>
    public static bool IsAdditiveMethodCompatible(
        IReadOnlyDictionary<long, ulong> requiredClientMethods,
        IReadOnlyDictionary<long, ulong> availableServerMethods)
    {
        ArgumentNullException.ThrowIfNull(requiredClientMethods);
        ArgumentNullException.ThrowIfNull(availableServerMethods);

        foreach (var (methodId, expectedHash) in requiredClientMethods)
        {
            if (!availableServerMethods.TryGetValue(methodId, out var actualHash) ||
                actualHash != expectedHash)
            {
                return false;
            }
        }
        return true;
    }
}
