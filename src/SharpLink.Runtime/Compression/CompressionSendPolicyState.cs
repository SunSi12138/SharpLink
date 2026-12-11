namespace SharpLink.Runtime;

internal sealed class CompressionSendPolicySnapshot
{
    private CompressionSendPolicySnapshot(
        bool enabled,
        int minimumPayloadBytes,
        int minimumSavingsBytes,
        double minimumSavingsRatio)
    {
        Enabled = enabled;
        MinimumPayloadBytes = minimumPayloadBytes;
        MinimumSavingsBytes = minimumSavingsBytes;
        MinimumSavingsRatio = minimumSavingsRatio;
    }

    internal bool Enabled { get; }
    internal int MinimumPayloadBytes { get; }
    internal int MinimumSavingsBytes { get; }
    internal double MinimumSavingsRatio { get; }

    internal static CompressionSendPolicySnapshot CreateInitial(SharpLinkCompressionSendPolicy policy)
        => CreateValidated(policy);

    internal static CompressionSendPolicySnapshot CreateValidated(SharpLinkCompressionSendPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var enabled = policy.Enabled;
        var minimumPayloadBytes = policy.MinimumPayloadBytes;
        var minimumSavingsBytes = policy.MinimumSavingsBytes;
        var minimumSavingsRatio = policy.MinimumSavingsRatio;
        ValidateValues(minimumPayloadBytes, minimumSavingsBytes, minimumSavingsRatio);
        return new CompressionSendPolicySnapshot(
            enabled, minimumPayloadBytes, minimumSavingsBytes, minimumSavingsRatio);
    }

    internal static void Validate(SharpLinkCompressionSendPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ValidateValues(policy.MinimumPayloadBytes, policy.MinimumSavingsBytes, policy.MinimumSavingsRatio);
    }

    private static void ValidateValues(
        int minimumPayloadBytes, int minimumSavingsBytes, double minimumSavingsRatio)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumPayloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(minimumSavingsBytes);
        if (double.IsNaN(minimumSavingsRatio) || minimumSavingsRatio is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(minimumSavingsRatio));
    }

    internal bool IsBeneficial(int originalBytes, int compressedBytes)
    {
        if (originalBytes < MinimumPayloadBytes || compressedBytes >= originalBytes)
            return false;
        var savings = originalBytes - compressedBytes;
        return savings >= MinimumSavingsBytes && savings >= originalBytes * MinimumSavingsRatio;
    }
}

internal sealed class CompressionSendPolicyState
{
    private readonly Lock _sessionPolicyGate = new();
    private CompressionSendPolicySnapshot _current;
    private RpcSessionFlushPolicyState? _sessionFlushPolicyState;

    private CompressionSendPolicyState(CompressionSendPolicySnapshot initial)
        => _current = initial;

    internal static CompressionSendPolicyState CreateInitial(SharpLinkCompressionSendPolicy policy)
        => new(CompressionSendPolicySnapshot.CreateInitial(policy));

    internal CompressionSendPolicySnapshot Current => Volatile.Read(ref _current);

    internal RpcSessionFlushPolicyState GetOrCreateSessionFlushPolicyState(
        RpcSessionFlushOptions? flushOptions,
        SharpLinkPerformanceProfile performanceProfile)
    {
        var state = Volatile.Read(ref _sessionFlushPolicyState);
        if (state is not null)
            return state;

        lock (_sessionPolicyGate)
        {
            state = _sessionFlushPolicyState;
            if (state is not null)
                return state;
            state = RpcSessionFlushPolicyState.Create(flushOptions, performanceProfile);
            Volatile.Write(ref _sessionFlushPolicyState, state);
            return state;
        }
    }

    internal void Update(SharpLinkCompressionSendPolicy policy)
    {
        var candidate = CompressionSendPolicySnapshot.CreateValidated(policy);
        Volatile.Write(ref _current, candidate);
    }
}

internal sealed class ResponseCompressionPreferenceSnapshot
{
    internal static ResponseCompressionPreferenceSnapshot InitialAllowed { get; } = new(0, allowed: true);

    internal ResponseCompressionPreferenceSnapshot(ulong generation, bool allowed)
    {
        Generation = generation;
        Allowed = allowed;
    }

    internal ulong Generation { get; }
    internal bool Allowed { get; }
}
