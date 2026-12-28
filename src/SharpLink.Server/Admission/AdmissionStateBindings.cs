namespace SharpLink.Server;

internal enum AdmissionRuleStateScope : byte
{
    Global,
    Contract,
    Method
}

internal enum AdmissionRateStateKind : byte
{
    None,
    TokenBucket,
    FixedWindow,
    SlidingWindow
}

internal readonly record struct AdmissionRateStateDefinition(
    AdmissionRateStateKind Kind,
    int Limit,
    int Secondary,
    long PeriodTicks,
    int Segments)
{
    internal static AdmissionRateStateDefinition Create(object? options)
        => options switch
        {
            SharpLinkTokenBucketLimitOptions value => new(
                AdmissionRateStateKind.TokenBucket,
                value.TokenLimit,
                value.TokensPerPeriod,
                value.ReplenishmentPeriod.Ticks,
                0),
            SharpLinkFixedWindowLimitOptions value => new(
                AdmissionRateStateKind.FixedWindow,
                value.PermitLimit,
                0,
                value.Window.Ticks,
                0),
            SharpLinkSlidingWindowLimitOptions value => new(
                AdmissionRateStateKind.SlidingWindow,
                value.PermitLimit,
                0,
                value.Window.Ticks,
                value.SegmentsPerWindow),
            _ => default
        };
}

internal readonly record struct AdmissionRuleStateDefinition(
    int ConcurrencyPermitLimit,
    AdmissionRateStateDefinition Rate)
{
    internal static AdmissionRuleStateDefinition Create(SharpLinkAdmissionRuleOptions options)
        => new(
            options.Concurrency?.PermitLimit ?? 0,
            AdmissionRateStateDefinition.Create(options.RateLimit));
}

internal readonly record struct AdmissionRuleStateKey(
    AdmissionRuleStateScope Scope,
    long ContractId,
    long MethodId)
{
    internal static AdmissionRuleStateKey Global { get; } =
        new(AdmissionRuleStateScope.Global, 0, 0);

    internal static AdmissionRuleStateKey Contract(long contractId)
        => new(AdmissionRuleStateScope.Contract, contractId, 0);

    internal static AdmissionRuleStateKey Method(long contractId, long methodId)
        => new(AdmissionRuleStateScope.Method, contractId, methodId);
}

internal readonly record struct AdmissionRateStateKey(
    AdmissionRuleStateKey Scope,
    AdmissionRateStateDefinition Definition,
    long Generation);

/// <summary>Explicit selector namespace identity, independent of mutable partition policy.</summary>
internal readonly record struct AdmissionPartitionStateKey(long Generation);

internal readonly record struct AdmissionRuleStateBinding(
    AdmissionRuleStateKey Key,
    AdmissionRuleRuntime Runtime,
    ResizableConcurrencyState? ConcurrencyState,
    AdmissionRateState? RateState);

internal readonly record struct AdmissionPartitionStateBinding(
    AdmissionPartitionStateKey Key,
    AdmissionPartitionPool Pool,
    Func<SharpLinkAdmissionContext, string?> Selector,
    AdmissionPartitionPolicyGeneration Policy);
