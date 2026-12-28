namespace SharpLink.Server;

internal sealed class AdmissionPartitionPolicyGeneration
{
    private int _programReferences = 1;

    internal AdmissionPartitionPolicyGeneration(
        AdmissionPartitionPool owner,
        SharpLinkPartitionAdmissionOptions options,
        long sequence)
    {
        Owner = owner ?? throw new ArgumentNullException(nameof(owner));
        Options = options.CloneValidated();
        Definition = AdmissionRuleStateDefinition.Create(Options);
        Sequence = sequence;
    }

    internal AdmissionPartitionPool Owner { get; }
    internal SharpLinkPartitionAdmissionOptions Options { get; }
    internal AdmissionRuleStateDefinition Definition { get; }
    internal long Sequence { get; }
    internal int ProgramReferences => Volatile.Read(ref _programReferences);

    internal void AddProgramReference()
    {
        if (Interlocked.Increment(ref _programReferences) <= 0)
            throw new InvalidOperationException("Admission partition policy reference count overflowed.");
    }

    internal int ReleaseProgramReference()
    {
        var remaining = Interlocked.Decrement(ref _programReferences);
        if (remaining < 0)
            throw new InvalidOperationException("Admission partition policy reference count underflowed.");
        return remaining;
    }
}

internal sealed class AdmissionPartitionEntry
{
    internal AdmissionPartitionEntry(AdmissionPartitionRuntimeGeneration generation)
    {
        Current = generation;
        Generations = [generation];
        generation.Entry = this;
    }

    internal AdmissionPartitionRuntimeGeneration Current;
    internal List<AdmissionPartitionRuntimeGeneration> Generations;
    internal int References;
    internal long IdleSince;
    internal bool IsIdle;
    internal bool IdleTimestampPending;
}

internal sealed class AdmissionPartitionRuntimeGeneration(
    AdmissionRuleRuntime runtime,
    ResizableConcurrencyState? concurrency,
    AdmissionRateState? rate,
    AdmissionPartitionPolicyGeneration policy)
{
    internal AdmissionRuleRuntime Runtime { get; } = runtime;
    internal AdmissionPartitionEntry? Entry;
    internal ResizableConcurrencyState? Concurrency { get; } = concurrency;
    internal AdmissionRateState? Rate { get; } = rate;
    internal AdmissionPartitionPolicyGeneration Policy { get; } = policy;
    internal int References;
    internal bool Retired;

    // Each owning local, request or accepted lease holds one pin, even when
    // several owners have captured the same generation.
    internal static void ReleasePin(ref AdmissionPartitionRuntimeGeneration? pin)
    {
        var generation = Interlocked.Exchange(ref pin, null);
        if (generation is not null)
            generation.Policy.Owner.Release(generation);
    }

    internal static void ReleasePinPreservingFailure(ref AdmissionPartitionRuntimeGeneration? pin)
    {
        // Release drops both counts before callbacks. Do not replace the
        // acquisition failure with a secondary exception from cleanup.
        try { ReleasePin(ref pin); }
        catch (Exception) { }
    }
}

internal sealed class AdmissionPartitionLease(
    AdmissionPartitionPool owner,
    AdmissionPartitionRuntimeGeneration generation) : IDisposable
{
    private AdmissionPartitionPool? _owner = owner;
    internal AdmissionRuleRuntime Runtime => generation.Runtime;
    internal int References => generation.Entry?.References ?? 0;
    public void Dispose()
        => Interlocked.Exchange(ref _owner, null)?.Release(generation);
}
