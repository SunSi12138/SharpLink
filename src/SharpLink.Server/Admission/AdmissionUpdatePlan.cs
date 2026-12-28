namespace SharpLink.Server;

internal readonly record struct AdmissionConcurrencyResize(
    ResizableConcurrencyState State,
    int PermitLimit);

internal readonly record struct AdmissionRateTransition(
    AdmissionRateState Source,
    AdmissionRateState? Target);

/// <summary>Prepared transition whose only live mutations are committed inside publication serialization.</summary>
internal sealed class AdmissionUpdatePlan
{
    private readonly AdmissionConcurrencyResize[] _resizes;
    private readonly AdmissionRateTransition[] _rateTransitions;
    private readonly AdmissionPartitionUpdate? _partitionUpdate;
    private int _committed;

    internal AdmissionUpdatePlan(
        IEnumerable<AdmissionConcurrencyResize> resizes,
        IEnumerable<AdmissionRateTransition> rateTransitions,
        AdmissionPartitionUpdate? partitionUpdate = null)
    {
        _resizes = [.. resizes];
        _rateTransitions = [.. rateTransitions];
        _partitionUpdate = partitionUpdate;
        foreach (var resize in _resizes)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resize.PermitLimit);
    }

    internal int ResizeCount => _resizes.Length;

    internal int RateTransitionCount => _rateTransitions.Length;

    internal int PartitionUpdateCount => _partitionUpdate is null ? 0 : 1;

    internal bool RequiresTargetCommit => _resizes.Length != 0 || _partitionUpdate is not null;

    internal void Commit(Action<int, int>? afterResize = null)
    {
        if (Interlocked.Exchange(ref _committed, 1) != 0)
            throw new InvalidOperationException("Admission update plan was committed more than once.");

        // Partition preparation creates all per-entry target objects before mutating the pool. Run it
        // first so an allocation/configuration failure cannot follow a successful Global/Contract/Method resize.
        _partitionUpdate?.Commit();

        for (var index = 0; index < _resizes.Length; index++)
        {
            var resize = _resizes[index];
            resize.State.Resize(resize.PermitLimit);
            afterResize?.Invoke(index, _resizes.Length);
        }

        foreach (var transition in _rateTransitions)
            transition.Source.CommitTransitionTo(transition.Target);
    }
}

/// <summary>Side-effect-free same-namespace target prepared before exact-source publication validation.</summary>
internal sealed class AdmissionPartitionUpdate(
    AdmissionPartitionPool pool,
    AdmissionPartitionPolicyGeneration sourcePolicy,
    AdmissionPartitionPolicyGeneration targetPolicy,
    SharpLinkPartitionAdmissionOptions targetOptions)
{
    private int _committed;

    internal void Commit()
    {
        if (Interlocked.Exchange(ref _committed, 1) != 0)
            throw new InvalidOperationException("Admission partition update was committed more than once.");
        pool.CommitUpdate(sourcePolicy, targetPolicy, targetOptions);
    }
}
