using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.RateLimiting;

namespace SharpLink.Server;

/// <summary>
/// Immutable admission policy/binding for one program generation. Mutable limiter, queue, permit,
/// and partition state is owned by the stable server-scoped <see cref="AdmissionStateKernel"/>.
/// </summary>
internal sealed partial class SharpLinkAdmissionController : IAsyncDisposable
{
    private readonly AdmissionStateKernel _kernel;
    private AdmissionRuleRuntime? _global;
    private FrozenDictionary<long, AdmissionRuleRuntime> _contracts;
    private FrozenDictionary<(long ContractId, long MethodId), AdmissionRuleRuntime> _methods;
    private readonly int _maxQueuedCalls;
    private readonly long _maxQueuedBytes;
    private readonly TimeSpan _maxQueueDelay;
    private readonly bool _queueOneWayCalls;
    private readonly TimeProvider _timeProvider;
    private AdmissionPartitionPool? _partitions;
    private AdmissionRuleStateBinding[] _ruleStateBindings;
    private AdmissionPartitionStateBinding? _partitionStateBinding;
    private readonly bool _ownsKernel;
    private AdmissionProgram? _program;

    private SharpLinkAdmissionController(
        AdmissionStateKernel kernel,
        int maxQueuedCalls,
        long maxQueuedBytes,
        TimeSpan maxQueueDelay,
        bool queueOneWayCalls,
        AdmissionRuleRuntime? global,
        FrozenDictionary<long, AdmissionRuleRuntime> contracts,
        FrozenDictionary<(long ContractId, long MethodId), AdmissionRuleRuntime> methods,
        AdmissionPartitionPool? partitions,
        AdmissionRuleStateBinding[] ruleStateBindings,
        AdmissionPartitionStateBinding? partitionStateBinding,
        TimeProvider timeProvider,
        bool ownsKernel)
    {
        _kernel = kernel;
        _maxQueuedCalls = maxQueuedCalls;
        _maxQueuedBytes = maxQueuedBytes;
        _maxQueueDelay = maxQueueDelay;
        _queueOneWayCalls = queueOneWayCalls;
        _timeProvider = timeProvider;
        _global = global;
        _contracts = contracts;
        _methods = methods;
        _partitions = partitions;
        _ruleStateBindings = ruleStateBindings;
        _partitionStateBinding = partitionStateBinding;
        _ownsKernel = ownsKernel;
    }

    internal static SharpLinkAdmissionController CreateDisabled(TimeProvider? timeProvider = null)
    {
        timeProvider ??= TimeProvider.System;
        var kernel = new AdmissionStateKernel(timeProvider);
        return new SharpLinkAdmissionController(
            kernel,
            0,
            0,
            TimeSpan.Zero,
            queueOneWayCalls: false,
            global: null,
            FrozenDictionary<long, AdmissionRuleRuntime>.Empty,
            FrozenDictionary<(long ContractId, long MethodId), AdmissionRuleRuntime>.Empty,
            partitions: null,
            [],
            partitionStateBinding: null,
            timeProvider,
            ownsKernel: true);
    }

    internal static SharpLinkAdmissionController Create(
        SharpLinkAdmissionControlOptions options,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(manifests);
        timeProvider ??= TimeProvider.System;
        var kernel = new AdmissionStateKernel(timeProvider);
        try
        {
            return Create(kernel, options, manifests, timeProvider, ownsKernel: true);
        }
        catch
        {
            SharpLinkAsyncCleanup.DisposeSynchronously(kernel);
            throw;
        }
    }

    internal static SharpLinkAdmissionController Create(
        AdmissionStateKernel kernel,
        SharpLinkAdmissionControlOptions options,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests,
        TimeProvider timeProvider,
        bool ownsKernel)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(manifests);
        ArgumentNullException.ThrowIfNull(timeProvider);
        options.Validate();
        ResolveRuleOptions(options, manifests, out var contractOptions, out var methodOptions);

        AdmissionRuleRuntime? global = null;
        var contractRules = new Dictionary<long, AdmissionRuleRuntime>(contractOptions.Count);
        var methodRules = new Dictionary<(long, long), AdmissionRuleRuntime>(methodOptions.Count);
        var bindings = new List<AdmissionRuleStateBinding>(1 + contractOptions.Count + methodOptions.Count);
        AdmissionPartitionStateBinding? partitionBinding = null;
        try
        {
            if (options.Global.HasLimit)
            {
                var binding = kernel.AcquireRuleState(
                    AdmissionRuleStateKey.Global,
                    options.Global,
                    "global");
                bindings.Add(binding);
                global = binding.Runtime;
            }

            foreach (var pair in contractOptions)
            {
                var binding = kernel.AcquireRuleState(
                    AdmissionRuleStateKey.Contract(pair.Key),
                    pair.Value,
                    "contract",
                    mayComposeStaticSlots: options.Partition is null && global is not null);
                bindings.Add(binding);
                contractRules.Add(pair.Key, binding.Runtime);
            }

            foreach (var pair in methodOptions)
            {
                var binding = kernel.AcquireRuleState(
                    AdmissionRuleStateKey.Method(pair.Key.Item1, pair.Key.Item2),
                    pair.Value,
                    "method",
                    mayComposeStaticSlots: options.Partition is null && (global is not null || contractRules.ContainsKey(pair.Key.Item1)));
                bindings.Add(binding);
                methodRules.Add(pair.Key, binding.Runtime);
            }

            AdmissionPartitionPool? partitions = null;
            if (options.Partition is { } partition)
            {
                var selector = options.PartitionSelector!;
                partitionBinding = kernel.AcquirePartitionState(selector, partition);
                partitions = partitionBinding.Value.Pool;
            }

            return new SharpLinkAdmissionController(
                kernel,
                options.MaxQueuedCalls,
                options.MaxQueuedBytes,
                options.MaxQueueDelay,
                options.QueueOneWayCalls,
                global,
                contractRules.ToFrozenDictionary(),
                methodRules.ToFrozenDictionary(),
                partitions,
                [.. bindings],
                partitionBinding,
                timeProvider,
                ownsKernel);
        }
        catch
        {
            var rollback = new SharpLinkAdmissionController(
                kernel,
                options.MaxQueuedCalls,
                options.MaxQueuedBytes,
                options.MaxQueueDelay,
                options.QueueOneWayCalls,
                global,
                contractRules.ToFrozenDictionary(),
                methodRules.ToFrozenDictionary(),
                partitionBinding?.Pool,
                [.. bindings],
                partitionBinding,
                timeProvider,
                ownsKernel: false);
            kernel.ReleaseUnpublishedBindings(rollback);
            throw;
        }
    }

    internal static SharpLinkAdmissionController CreateUpdate(
        AdmissionStateKernel kernel,
        SharpLinkAdmissionController source,
        SharpLinkAdmissionControlOptions options,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests,
        TimeProvider timeProvider,
        out AdmissionUpdatePlan updatePlan)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(manifests);
        ArgumentNullException.ThrowIfNull(timeProvider);
        options.Validate();
        ResolveRuleOptions(options, manifests, out var contractOptions, out var methodOptions);

        AdmissionRuleRuntime? global = null;
        var contractRules = new Dictionary<long, AdmissionRuleRuntime>(contractOptions.Count);
        var methodRules = new Dictionary<(long, long), AdmissionRuleRuntime>(methodOptions.Count);
        var bindings = new List<AdmissionRuleStateBinding>(1 + contractOptions.Count + methodOptions.Count);
        var resizes = new List<AdmissionConcurrencyResize>();
        var rateTransitions = new List<AdmissionRateTransition>();
        AdmissionPartitionStateBinding? partitionBinding = null;
        AdmissionPartitionUpdate? partitionUpdate = null;
        try
        {
            if (options.Global.HasLimit)
            {
                var binding = kernel.AcquireRuleStateForUpdate(
                    AdmissionRuleStateKey.Global,
                    options.Global,
                    source._global,
                    "global",
                    resizes,
                    rateTransitions);
                bindings.Add(binding);
                global = binding.Runtime;
            }
            else if (source._global?.RateState is { } removedGlobalRate)
            {
                rateTransitions.Add(new AdmissionRateTransition(removedGlobalRate, null));
            }

            foreach (var pair in contractOptions)
            {
                source._contracts.TryGetValue(pair.Key, out var sourceRuntime);
                var binding = kernel.AcquireRuleStateForUpdate(
                    AdmissionRuleStateKey.Contract(pair.Key),
                    pair.Value,
                    sourceRuntime,
                    "contract",
                    resizes,
                    rateTransitions,
                    mayComposeStaticSlots: options.Partition is null && global is not null);
                bindings.Add(binding);
                contractRules.Add(pair.Key, binding.Runtime);
            }
            foreach (var sourcePair in source._contracts)
            {
                if (!contractOptions.ContainsKey(sourcePair.Key) &&
                    sourcePair.Value.RateState is { } removedRate)
                {
                    rateTransitions.Add(new AdmissionRateTransition(removedRate, null));
                }
            }

            foreach (var pair in methodOptions)
            {
                source._methods.TryGetValue(pair.Key, out var sourceRuntime);
                var binding = kernel.AcquireRuleStateForUpdate(
                    AdmissionRuleStateKey.Method(pair.Key.Item1, pair.Key.Item2),
                    pair.Value,
                    sourceRuntime,
                    "method",
                    resizes,
                    rateTransitions,
                    mayComposeStaticSlots: options.Partition is null && (global is not null || contractRules.ContainsKey(pair.Key.Item1)));
                bindings.Add(binding);
                methodRules.Add(pair.Key, binding.Runtime);
            }
            foreach (var sourcePair in source._methods)
            {
                if (!methodOptions.ContainsKey(sourcePair.Key) &&
                    sourcePair.Value.RateState is { } removedRate)
                {
                    rateTransitions.Add(new AdmissionRateTransition(removedRate, null));
                }
            }

            AdmissionPartitionPool? partitions = null;
            if (options.Partition is { } partition)
            {
                var selector = options.PartitionSelector!;
                partitionBinding = kernel.AcquirePartitionStateForUpdate(
                    source._partitionStateBinding,
                    selector,
                    partition,
                    out partitionUpdate);
                partitions = partitionBinding.Value.Pool;
            }

            updatePlan = new AdmissionUpdatePlan(resizes, rateTransitions, partitionUpdate);
            return new SharpLinkAdmissionController(
                kernel,
                options.MaxQueuedCalls,
                options.MaxQueuedBytes,
                options.MaxQueueDelay,
                options.QueueOneWayCalls,
                global,
                contractRules.ToFrozenDictionary(),
                methodRules.ToFrozenDictionary(),
                partitions,
                [.. bindings],
                partitionBinding,
                timeProvider,
                ownsKernel: false);
        }
        catch
        {
            var rollback = new SharpLinkAdmissionController(
                kernel,
                options.MaxQueuedCalls,
                options.MaxQueuedBytes,
                options.MaxQueueDelay,
                options.QueueOneWayCalls,
                global,
                contractRules.ToFrozenDictionary(),
                methodRules.ToFrozenDictionary(),
                partitionBinding?.Pool,
                [.. bindings],
                partitionBinding,
                timeProvider,
                ownsKernel: false);
            kernel.ReleaseUnpublishedBindings(rollback);
            throw;
        }
    }

    internal AdmissionStateKernel Kernel => _kernel;

    internal AdmissionProgram? Program => Volatile.Read(ref _program);

    internal bool IsEnabled
        => _global is not null || _contracts.Count != 0 || _methods.Count != 0 || _partitions is not null;

    internal IReadOnlyList<AdmissionRuleStateBinding> RuleStateBindings => _ruleStateBindings;

    internal AdmissionPartitionStateBinding? PartitionStateBinding => _partitionStateBinding;

    internal object? GlobalStateForTests => _global?.SharedStateForTests;

    internal object? ContractStateForTests(long contractId)
        => _contracts.GetValueOrDefault(contractId)?.SharedStateForTests;

    internal object? MethodStateForTests(long contractId, long methodId)
        => _methods.GetValueOrDefault((contractId, methodId))?.SharedStateForTests;

    internal ResizableConcurrencyState? GlobalConcurrencyStateForTests => _global?.ConcurrencyState;

    internal AdmissionRateState? GlobalRateStateForTests => _global?.RateState;

    internal ResizableConcurrencyState? ContractConcurrencyStateForTests(long contractId)
        => _contracts.GetValueOrDefault(contractId)?.ConcurrencyState;

    internal AdmissionRateState? ContractRateStateForTests(long contractId)
        => _contracts.GetValueOrDefault(contractId)?.RateState;

    internal ResizableConcurrencyState? MethodConcurrencyStateForTests(long contractId, long methodId)
        => _methods.GetValueOrDefault((contractId, methodId))?.ConcurrencyState;

    internal AdmissionRateState? MethodRateStateForTests(long contractId, long methodId)
        => _methods.GetValueOrDefault((contractId, methodId))?.RateState;

    internal AdmissionPartitionPool? PartitionStateForTests => _partitions;

    internal int MaxQueuedCallsForTests => _maxQueuedCalls;
    internal long MaxQueuedBytesForTests => _maxQueuedBytes;
    internal TimeSpan MaxQueueDelayForTests => _maxQueueDelay;

    internal void AttachProgram(AdmissionProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (Interlocked.CompareExchange(ref _program, program, null) is not null)
            throw new InvalidOperationException("Admission policy binding already belongs to a program generation.");
    }

    internal void DetachReclaimedState(AdmissionProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _program, null, program), program))
        {
            throw new InvalidOperationException(
                "Admission program/controller ownership was not intact during reclamation.");
        }

        _global = null;
        _contracts = FrozenDictionary<long, AdmissionRuleRuntime>.Empty;
        _methods = FrozenDictionary<(long ContractId, long MethodId), AdmissionRuleRuntime>.Empty;
        _partitions = null;
        _ruleStateBindings = [];
        _partitionStateBinding = null;
    }

    internal ValueTask<AdmissionDecision> AcquireAsync(
        in AdmissionRequestContext context,
        int retainedBytes,
        bool allowQueue,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        ServerCallCancellationState? queuedPlainCall = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retainedBytes);
        if (_kernel.IsDraining)
            return ValueTask.FromResult(AdmissionDecision.Reject("draining", SharpLinkErrorCode.Unavailable));

        AdmissionPartitionRuntimeGeneration? partition = null;
        var triedPartitionSlot = false;
        AdmissionLimiterSlot failedSlot = default;
        if (_partitions is not null)
        {
            partition = _partitions.TryPin(context.Materialize(), _partitionStateBinding!.Value.Policy);
            if (partition is null)
                return ValueTask.FromResult(AdmissionDecision.Reject("partition_capacity"));

            // The pinned generation already owns its sole concurrency slot.
            // Construct an AdmissionRequest only if this attempt needs the queue.
            if (_global is null && _contracts.Count == 0 && _methods.Count == 0 &&
                partition.Runtime is { SlotCount: 1, ConcurrencyState: not null } partitionRule)
            {
                var slot = partitionRule.SingleSlot;
                if (AdmissionSingleSlot.TryAcquireReservedConcurrency(_kernel, partitionRule.ConcurrencyState!, ref partition, out var accepted))
                    return ValueTask.FromResult(AdmissionDecision.Accept(accepted!));

                if (!allowQueue || !CanQueueCalls)
                {
                    AdmissionPartitionRuntimeGeneration.ReleasePin(ref partition);
                    return ValueTask.FromResult(AdmissionDecision.Reject(slot.Reason, slot.Scope));
                }

                triedPartitionSlot = true;
                failedSlot = slot;
            }
        }

        AdmissionRuleRuntime? singleRule = null;
        var request = partition is null ? CreateRequest(context, null, out singleRule) :
            CreatePinnedPartitionRequest(context, partition);
        // A configured policy with no matching limiter still owns a logical permit until completion.
        if (request is null && singleRule is null)
            return ValueTask.FromResult(AdmissionDecision.Accept(
                new AdmissionLease(_kernel, Array.Empty<RateLimitLease?>(), partition: null)));

        AdmissionLease? lease = null;
        if (!triedPartitionSlot && (request is null
            ? AdmissionSingleSlot.TryAcquire(_kernel, singleRule!.SingleSlot, null, null,
                ref partition, out lease, out failedSlot)
            : request.TryAcquire(_kernel, out lease, out failedSlot)))
            return ValueTask.FromResult(AdmissionDecision.Accept(lease!));

        if (!allowQueue || !CanQueueCalls)
        {
            request?.Dispose();
            return ValueTask.FromResult(AdmissionDecision.Reject(failedSlot.Reason, failedSlot.Scope));
        }

        // Keep failure before queue accounting and borrow the immutable rule's descriptors.
        request ??= singleRule!.CreateSingleUnpartitionedRequest();
        if (!_kernel.TryReserveQueue(retainedBytes, _maxQueuedCalls, _maxQueuedBytes, out var queueReason))
        {
            request.Dispose();
            return ValueTask.FromResult(queueReason == "draining"
                ? AdmissionDecision.Reject(queueReason, SharpLinkErrorCode.Unavailable)
                : AdmissionDecision.Reject(queueReason));
        }
        if (queuedPlainCall is not null && partition is null && request.HasSingleSlot &&
            failedSlot.Limiter is AdmissionRateState && ReferenceEquals(_timeProvider, TimeProvider.System))
        {
            return PublishSingleRateWait(request, failedSlot, retainedBytes, deadline, cancellationToken,
                queuedPlainCall.CaptureLease(queuedPlainCall.RequestId));
        }
        return WaitForAdmissionAsync(
            request,
            failedSlot,
            retainedBytes,
            deadline,
            cancellationToken);
    }

    internal void StopAccepting() => _kernel.StopAccepting();

    internal void GrantConcurrencyWaitersAfterTargetCommit()
    {
        foreach (var binding in _ruleStateBindings)
            binding.ConcurrencyState?.GrantWaitersAfterTargetCommit();
        _partitions?.GrantConcurrencyWaitersAfterTargetCommit();
    }

    private AdmissionRequest? CreatePinnedPartitionRequest(
        in AdmissionRequestContext context, AdmissionPartitionRuntimeGeneration? partition)
    {
        try
        {
            return CreateRequest(context, partition, out _);
        }
        catch (Exception)
        {
            AdmissionPartitionRuntimeGeneration.ReleasePinPreservingFailure(ref partition);
            throw;
        }
    }

    private AdmissionRequest? CreateRequest(
        in AdmissionRequestContext context,
        AdmissionPartitionRuntimeGeneration? partition,
        out AdmissionRuleRuntime? singleRule)
    {
        singleRule = null;
        _contracts.TryGetValue(context.ContractId, out var contract);
        _methods.TryGetValue((context.ContractId, context.MethodId), out var method);
        if (partition is { Runtime.SlotCount: > 0 } && _global is null && contract is null && method is null)
            return partition.Runtime.CreatePartitionRequest(partition);

        var count = (_global?.SlotCount ?? 0) +
                    (contract?.SlotCount ?? 0) +
                    (method?.SlotCount ?? 0) +
                    (partition?.Runtime.SlotCount ?? 0);
        if (count == 1 && partition is null)
        {
            singleRule = _global is { SlotCount: 1 } ? _global :
                contract is { SlotCount: 1 } ? contract : method!;
            return null;
        }
        if (partition is null)
        {
            if (count == 0)
                return null;
            return (method ?? contract ?? _global)!.CreateUnpartitionedMultiSlotRequest(
                count, _global, contract, method);
        }

        var slots = count == 0 ? Array.Empty<AdmissionLimiterSlot>() : new AdmissionLimiterSlot[count];
        count = 0;
        _global?.AppendTo(slots, ref count);
        contract?.AppendTo(slots, ref count);
        method?.AppendTo(slots, ref count);
        partition?.Runtime.AppendTo(slots, ref count);
        return new AdmissionRequest(slots, count, partition);
    }

    private static AdmissionDecision RejectExpiredAdmissionWait(
        AdmissionLimiterSlot failedSlot,
        bool deadlineLimitsWait)
        => deadlineLimitsWait
            ? AdmissionDecision.Reject("deadline", SharpLinkErrorCode.DeadlineExceeded)
            : AdmissionDecision.Reject(failedSlot.Reason, failedSlot.Scope);





    internal int ActivePermits => _kernel.ActivePermits;
    internal int QueuedCalls => _kernel.QueuedCalls;
    internal long QueuedBytes => _kernel.QueuedBytes;
    internal int ActivePartitions => _partitions?.Count ?? 0;
    internal bool QueueOneWayCalls => _queueOneWayCalls;
    internal bool CanQueueCalls => _maxQueuedCalls != 0;

    public ValueTask DisposeAsync()
        => _ownsKernel ? _kernel.DisposeAsync() : ValueTask.CompletedTask;

    private static void ResolveRuleOptions(
        SharpLinkAdmissionControlOptions options,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests,
        out Dictionary<long, SharpLinkAdmissionRuleOptions> contractOptions,
        out Dictionary<(long, long), SharpLinkAdmissionRuleOptions> methodOptions)
    {
        var contractsByType = new Dictionary<Type, SharpLinkGeneratedContractDescriptor>();
        foreach (var manifest in manifests)
        {
            foreach (var contract in manifest.Contracts)
                contractsByType.TryAdd(contract.ContractType, contract);
        }

        contractOptions = [];
        methodOptions = [];
        foreach (var registration in options.Rules)
        {
            var contractId = registration.ContractId;
            SharpLinkGeneratedContractDescriptor? contract = null;
            if (registration.ContractType is { } contractType)
            {
                if (!contractsByType.TryGetValue(contractType, out contract))
                    throw new InvalidOperationException(
                        $"Generated contract '{contractType.FullName}' required by admission control was not found.");
                contractId = contract.ContractId;
            }
            if (contractId is null or 0)
                throw new InvalidOperationException("Admission contract identity was not resolved.");

            if (registration.MethodName is null && registration.MethodId is null)
            {
                if (!contractOptions.TryAdd(contractId.Value, registration.Rule))
                {
                    throw new InvalidOperationException(
                        $"Admission control has duplicate rules for contract {contractId.Value}.");
                }
                continue;
            }

            var methodId = registration.MethodId;
            if (registration.MethodName is { } methodName)
            {
                contract ??= contractsByType.Values.FirstOrDefault(candidate => candidate.ContractId == contractId.Value);
                if (contract is null)
                    throw new InvalidOperationException(
                        $"Generated contract {contractId.Value} required to resolve method '{methodName}' was not found.");
                var matches = contract.Methods.Where(method =>
                    string.Equals(method.Name, methodName, StringComparison.Ordinal)).ToArray();
                if (matches.Length != 1)
                {
                    throw new InvalidOperationException(matches.Length == 0
                        ? $"Generated method '{contract.ContractName}.{methodName}' was not found."
                        : $"Generated method name '{contract.ContractName}.{methodName}' is ambiguous; configure stable IDs instead.");
                }
                methodId = matches[0].MethodId;
            }
            if (methodId is null or 0)
                throw new InvalidOperationException("Admission method identity was not resolved.");
            var key = (contractId.Value, methodId.Value);
            if (!methodOptions.TryAdd(key, registration.Rule))
            {
                throw new InvalidOperationException(
                    $"Admission control has duplicate rules for method {key.Item1}/{key.Item2}.");
            }
        }
    }
}

internal readonly record struct AdmissionDecision(
    AdmissionLease? Lease,
    string? Reason,
    string? Scope,
    SharpLinkErrorCode ErrorCode)
{
    internal bool HasBoundLogicalPermit { get; private init; }
    internal bool IsAcquired => Lease is not null || HasBoundLogicalPermit;
    internal static AdmissionDecision Accept(AdmissionLease lease)
        => new(lease, null, null, SharpLinkErrorCode.Unknown);
    internal static AdmissionDecision AcceptBoundLogicalPermit()
        => new(null, null, null, SharpLinkErrorCode.Unknown) { HasBoundLogicalPermit = true };
    internal static AdmissionDecision Reject(
        string reason,
        string scope = "queue",
        SharpLinkErrorCode errorCode = SharpLinkErrorCode.ResourceExhausted)
        => new(null, reason, scope, errorCode);
    internal static AdmissionDecision Reject(string reason, SharpLinkErrorCode errorCode)
        => new(null, reason, "server", errorCode);
}

internal sealed class AdmissionLease : IDisposable
{
    private AdmissionStateKernel? _owner;
    // The existing single-resource slot carries either a normal lease or a reserved concurrency permit.
    private object? _singleResource;
    // Either the second inline permit or the original wider set; no extra receipt field.
    private object? _additionalLeases;
    private AdmissionPartitionRuntimeGeneration? _partition;

    internal AdmissionLease(
        AdmissionStateKernel owner,
        RateLimitLease singleLease,
        AdmissionPartitionRuntimeGeneration? partition)
    {
        _owner = owner;
        _singleResource = singleLease;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    internal AdmissionLease(
        AdmissionStateKernel owner,
        ResizableConcurrencyState reservedConcurrencyPermit,
        AdmissionPartitionRuntimeGeneration? partition)
    {
        _owner = owner;
        _singleResource = reservedConcurrencyPermit;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    internal AdmissionLease(
        RateLimitLease firstLease,
        RateLimitLease secondLease,
        AdmissionPartitionRuntimeGeneration? partition)
    {
        _singleResource = firstLease;
        _additionalLeases = secondLease;
        _partition = partition;
    }

    internal void PublishInlinePair(AdmissionStateKernel owner)
    {
        _owner = owner;
        owner.OnLeaseCreated();
    }

    internal AdmissionLease(
        AdmissionStateKernel owner,
        RateLimitLease?[] leases,
        AdmissionPartitionRuntimeGeneration? partition)
    {
        _owner = owner;
        _additionalLeases = leases;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        if (owner is null)
            return;
        var single = Interlocked.Exchange(ref _singleResource, null);
        if (single is ResizableConcurrencyState reservedConcurrencyPermit)
        {
            try
            {
                try
                {
                    reservedConcurrencyPermit.ReleaseReservedPermit();
                }
                catch
                {
                    AdmissionPartitionRuntimeGeneration.ReleasePinPreservingFailure(ref _partition);
                    throw;
                }
                AdmissionPartitionRuntimeGeneration.ReleasePin(ref _partition);
            }
            finally
            {
                owner.OnLeaseDisposed();
            }
            return;
        }
        var additional = Interlocked.Exchange(ref _additionalLeases, null);
        if (additional is RateLimitLease secondLease)
        {
            DisposeInlinePair(owner, (RateLimitLease)single!, secondLease);
            return;
        }
        ((RateLimitLease?)single)?.Dispose();
        if (additional is RateLimitLease?[] leases)
        {
            for (var index = leases.Length - 1; index >= 0; index--)
                leases[index]?.Dispose();
        }
        try
        {
            AdmissionPartitionRuntimeGeneration.ReleasePin(ref _partition);
        }
        finally
        {
            // Partition cleanup can read a user-supplied clock. A fault cannot
            // keep the owner's final permit counted after it has been released.
            owner.OnLeaseDisposed();
        }
    }

    private void DisposeInlinePair(
        AdmissionStateKernel owner,
        RateLimitLease firstLease,
        RateLimitLease secondLease)
    {
        // Release downstream first, but do not leak the upstream grant or
        // the raw pin if a physical return wakes a failing waiter.
        Exception? failure = null;
        try { secondLease.Dispose(); }
        catch (Exception exception) { failure = exception; }
        try { firstLease.Dispose(); }
        catch (Exception exception) { failure ??= exception; }
        try { AdmissionPartitionRuntimeGeneration.ReleasePin(ref _partition); }
        catch (Exception exception) { failure ??= exception; }
        try { owner.OnLeaseDisposed(); }
        catch (Exception exception) { failure ??= exception; }
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }
}

internal sealed class AdmissionRequest(
    AdmissionLimiterSlot[] slots,
    int slotCount,
    AdmissionPartitionRuntimeGeneration? partition) : IDisposable
{
    private AdmissionPartitionRuntimeGeneration? _partition = partition;
    private RateLimitLease?[]? _retainedLeases;
    private readonly bool _tracksConcurrencyTargetVersion =
        slotCount > 1 && HasMultipleVersionedConcurrencySlots(slots, slotCount);

    internal bool HasSingleSlot => slotCount == 1;

    internal bool TracksConcurrencyTargetVersion => _tracksConcurrencyTargetVersion;

    internal bool TryAcquire(
        AdmissionStateKernel owner,
        out AdmissionLease? admissionLease,
        out AdmissionLimiterSlot failedSlot)
        => TryAcquireCore(owner, null, null, out admissionLease, out failedSlot);

    internal bool TryAcquireUsing(
        AdmissionStateKernel owner,
        IAdmissionLimiter suppliedLimiter,
        RateLimitLease suppliedLease,
        out AdmissionLease? admissionLease,
        out AdmissionLimiterSlot failedSlot)
        => TryAcquireCore(owner, suppliedLimiter, suppliedLease, out admissionLease, out failedSlot);

    private bool TryAcquireCore(
        AdmissionStateKernel owner,
        IAdmissionLimiter? suppliedLimiter,
        RateLimitLease? suppliedLease,
        out AdmissionLease? admissionLease,
        out AdmissionLimiterSlot failedSlot)
    {
        var retainedLeases = _retainedLeases;

        if (slotCount == 1)
            return AdmissionSingleSlot.TryAcquire(
                owner,
                slots[0],
                suppliedLimiter,
                suppliedLease,
                ref _partition,
                out admissionLease,
                out failedSlot);

        var useInlineLeases = slotCount == 2;
        InlineAttemptLeases inlineLeases = default;
        RateLimitLease?[]? leaseArray = null;
        scoped Span<RateLimitLease?> leases = default;
        if (useInlineLeases)
            leases = inlineLeases;
        var currentSuppliedLimiter = suppliedLimiter;
        var currentSuppliedLease = suppliedLease;
        var suppliedIndex = -1;
        if (currentSuppliedLease is not null)
        {
            for (var index = 0; index < slotCount; index++)
            {
                if (!ReferenceEquals(slots[index].Limiter, currentSuppliedLimiter))
                    continue;
                suppliedIndex = index;
                if (slots[index].RetainOnFailure)
                {
                    try
                    {
                        retainedLeases = RetainLease(index, currentSuppliedLease);
                    }
                    catch (OutOfMemoryException)
                    {
                        RollbackAfterRetentionStorageFailure(default, 0, currentSuppliedLease, index);
                        throw;
                    }
                }
                break;
            }
            if (suppliedIndex < 0)
            {
                currentSuppliedLease.Dispose();
                throw new InvalidOperationException("The supplied admission limiter is not part of this request.");
            }
        }

        while (true)
        {
            var targetVersion = _tracksConcurrencyTargetVersion
                ? owner.ReadStableConcurrencyTargetVersion()
                : 0;

            if (_tracksConcurrencyTargetVersion &&
                currentSuppliedLease is not null &&
                currentSuppliedLimiter is ResizableConcurrencyState suppliedConcurrency &&
                suppliedConcurrency.TracksTargetVersion &&
                !suppliedConcurrency.IsLeaseFromTargetVersion(currentSuppliedLease, targetVersion))
            {
                currentSuppliedLease.Dispose();
                currentSuppliedLease = null;
                currentSuppliedLimiter = null;
                suppliedIndex = -1;
            }

            var failedIndex = -1;
            failedSlot = default;
            for (var index = 0; index < slotCount; index++)
            {
                var lease = retainedLeases?[index] ??
                    (index == suppliedIndex && currentSuppliedLease is not null
                        ? currentSuppliedLease
                        : slots[index].Limiter.AttemptAcquire(1));

                if (!lease.IsAcquired)
                {
                    lease.Dispose();
                    if (!leases.IsEmpty)
                        DisposeAttemptLeases(leases, index, retainedLeases);
                    if (currentSuppliedLease is not null &&
                        suppliedIndex > index &&
                        !ReferenceEquals(retainedLeases?[suppliedIndex], currentSuppliedLease))
                    {
                        currentSuppliedLease.Dispose();
                    }
                    failedIndex = index;
                    failedSlot = slots[index];
                    break;
                }

                if (leases.IsEmpty)
                {
                    try
                    {
                        leaseArray = new RateLimitLease?[slotCount];
                        leases = leaseArray;
                    }
                    catch (OutOfMemoryException)
                    {
                        ReleaseGrantsAfterAttemptStorageFailure(lease, index, currentSuppliedLease, suppliedIndex);
                        throw;
                    }
                }
                leases[index] = lease;
                // Keep a rate receipt only if another slot or a target change could roll back this attempt.
                if (slots[index].RetainOnFailure && (index + 1 < slotCount || _tracksConcurrencyTargetVersion))
                {
                    try
                    {
                        retainedLeases = RetainLease(index, lease);
                    }
                    catch (OutOfMemoryException)
                    {
                        RollbackAfterRetentionStorageFailure(leases, index + 1, currentSuppliedLease, suppliedIndex);
                        throw;
                    }
                }
            }

            if (failedIndex >= 0)
            {
                if (_tracksConcurrencyTargetVersion &&
                    !owner.IsConcurrencyTargetVersionCurrent(targetVersion))
                {
                    ResetSuppliedConcurrency(
                        ref currentSuppliedLimiter,
                        ref currentSuppliedLease,
                        ref suppliedIndex);
                    continue;
                }

                admissionLease = null;
                return false;
            }

            if (_tracksConcurrencyTargetVersion &&
                !owner.IsConcurrencyTargetVersionCurrent(targetVersion))
            {
                DisposeAttemptLeases(leases, slotCount, retainedLeases);
                ResetSuppliedConcurrency(
                    ref currentSuppliedLimiter,
                    ref currentSuppliedLease,
                    ref suppliedIndex);
                continue;
            }

            if (useInlineLeases)
            {
                // Allocate before surrendering the request's ownership. If allocation fails,
                // the existing cold rollback still sees the raw pin and both grants.
                try
                {
                    admissionLease = new AdmissionLease(leases[0]!, leases[1]!, _partition);
                }
                catch (OutOfMemoryException)
                {
                    RollbackAfterRetentionStorageFailure(leases, slotCount, currentSuppliedLease, suppliedIndex);
                    throw;
                }

                if (retainedLeases is not null)
                    Array.Clear(retainedLeases, 0, slotCount);
                Interlocked.Exchange(ref _partition, null);
                admissionLease.PublishInlinePair(owner);
            }
            else
            {
                if (retainedLeases is not null)
                    Array.Clear(retainedLeases, 0, slotCount);
                var ownedPartition = Interlocked.Exchange(ref _partition, null);
                admissionLease = new AdmissionLease(owner, leaseArray ?? Array.Empty<RateLimitLease?>(), ownedPartition);
            }
            failedSlot = default;
            return true;
        }
    }

    public void Dispose()
    {
        if (_retainedLeases is not null)
            for (var index = _retainedLeases.Length - 1; index >= 0; index--)
                Interlocked.Exchange(ref _retainedLeases[index], null)?.Dispose();
        AdmissionPartitionRuntimeGeneration.ReleasePin(ref _partition);
    }

    private void ReleaseGrantsAfterAttemptStorageFailure(
        RateLimitLease lease, int index, RateLimitLease? suppliedLease, int suppliedIndex)
    {
        // No attempt storage exists yet, so these grants are not visible to earlier-attempt cleanup.
        try
        {
            if (!ReferenceEquals(_retainedLeases?[index], lease))
                lease.Dispose();
        }
        finally
        {
            try
            {
                if (suppliedLease is not null && suppliedIndex > index &&
                    !ReferenceEquals(_retainedLeases?[suppliedIndex], suppliedLease))
                    suppliedLease.Dispose();
            }
            finally
            {
                Dispose();
            }
        }
    }

    private void RollbackAfterRetentionStorageFailure(
        Span<RateLimitLease?> attempt, int recordedCount, RateLimitLease? suppliedLease, int suppliedIndex)
    {
        // The ordinary rollback is unchanged. Preserve the original storage OOM,
        // and do not let a second failure while returning one grant leak the rest.
        var retained = _retainedLeases;
        if (!attempt.IsEmpty)
        {
            for (var index = recordedCount - 1; index >= 0; index--)
            {
                var lease = attempt[index];
                attempt[index] = null;
                if (!ReferenceEquals(retained?[index], lease))
                    DisposeAfterRetentionFailure(lease);
            }
        }
        if (suppliedLease is not null && suppliedIndex >= recordedCount &&
            !ReferenceEquals(retained?[suppliedIndex], suppliedLease))
            DisposeAfterRetentionFailure(suppliedLease);
        if (retained is not null)
        {
            for (var index = retained.Length - 1; index >= 0; index--)
                DisposeAfterRetentionFailure(Interlocked.Exchange(ref retained[index], null));
        }
        AdmissionPartitionRuntimeGeneration.ReleasePinPreservingFailure(ref _partition);
    }

    private static void DisposeAfterRetentionFailure(IDisposable? owner)
    {
        try { owner?.Dispose(); }
        catch (Exception) { /* Keep the original storage OOM and continue returning ownership. */ }
    }

    private static void DisposeAttemptLeases(
        Span<RateLimitLease?> leases,
        int count,
        RateLimitLease?[]? retainedLeases)
    {
        for (var index = count - 1; index >= 0; index--)
        {
            var lease = leases[index];
            leases[index] = null;
            if (lease is not null && !ReferenceEquals(retainedLeases?[index], lease))
                lease.Dispose();
        }
    }

    private static void ResetSuppliedConcurrency(
        ref IAdmissionLimiter? suppliedLimiter,
        ref RateLimitLease? suppliedLease,
        ref int suppliedIndex)
    {
        if (suppliedLimiter is not ResizableConcurrencyState concurrency ||
            !concurrency.TracksTargetVersion)
        {
            return;
        }

        suppliedLimiter = null;
        suppliedLease = null;
        suppliedIndex = -1;
    }

    private RateLimitLease?[] RetainLease(int index, RateLimitLease lease)
    {
        var retained = _retainedLeases ??= new RateLimitLease?[slotCount];
        retained[index] = lease;
        return retained;
    }

    [InlineArray(2)]
    private struct InlineAttemptLeases
    {
        private RateLimitLease? _first;
    }

    private static bool HasMultipleVersionedConcurrencySlots(
        AdmissionLimiterSlot[] slots,
        int slotCount)
    {
        var count = 0;
        for (var index = 0; index < slotCount; index++)
        {
            if (slots[index].Limiter is not ResizableConcurrencyState { TracksTargetVersion: true })
                continue;
            if (++count > 1)
                return true;
        }
        return false;
    }
}

internal readonly record struct AdmissionLimiterSlot(
    IAdmissionLimiter Limiter,
    string Scope,
    string Reason,
    bool RetainOnFailure);

/// <summary>Immutable per-program rule binding over independently owned stable component state.</summary>
internal partial class AdmissionRuleRuntime : IDisposable
{
    private readonly AdmissionLimiterSlot[] _slots;
    private readonly bool _ownsStates;

    private AdmissionRuleRuntime(
        ResizableConcurrencyState? concurrency,
        AdmissionRateState? rate,
        string scope,
        bool ownsStates)
    {
        ConcurrencyState = concurrency;
        RateState = rate;
        _ownsStates = ownsStates;
        var slotCount = (concurrency is null ? 0 : 1) + (rate is null ? 0 : 1);
        _slots = new AdmissionLimiterSlot[slotCount];
        var index = 0;
        if (concurrency is not null)
            _slots[index++] = new AdmissionLimiterSlot(concurrency, scope, "concurrency", RetainOnFailure: false);
        if (rate is not null)
            _slots[index] = new AdmissionLimiterSlot(rate, scope, "rate", RetainOnFailure: true);
    }

    internal int SlotCount => _slots.Length;

    internal AdmissionLimiterSlot SingleSlot => _slots[0];

    internal AdmissionRequest CreateSingleUnpartitionedRequest()
        => new(_slots, 1, partition: null);

    // The captured generation owns the descriptors; the request still owns its leases.
    internal AdmissionRequest CreatePartitionRequest(AdmissionPartitionRuntimeGeneration partition)
        => new(_slots, _slots.Length, partition);

    internal ResizableConcurrencyState? ConcurrencyState { get; }

    internal AdmissionRateState? RateState { get; }

    internal AdmissionRateStateDefinition RateDefinition => RateState?.Definition ?? default;

    internal object? SharedStateForTests => (object?)ConcurrencyState ?? RateState;

    internal static AdmissionRuleRuntime CreateBound(
        ResizableConcurrencyState? concurrency,
        AdmissionRateState? rate,
        string scope,
        bool mayComposeStaticSlots = false)
        => mayComposeStaticSlots ? new CompositeProgramRule(concurrency, rate, scope) :
            new AdmissionRuleRuntime(concurrency, rate, scope, ownsStates: false);


    internal void AppendTo(AdmissionLimiterSlot[] destination, ref int count)
    {
        foreach (var slot in _slots)
            destination[count++] = slot;
    }

    public void Dispose()
    {
        if (!_ownsStates)
            return;
        ConcurrencyState?.Dispose();
        RateState?.Dispose();
    }
}

/// <summary>
/// Kernel-owned selector namespace. Mutable policy targets and per-entry limiter generations change
/// transactionally while the entry dictionary remains authoritative for selector-compatible updates.
/// </summary>
internal sealed partial class AdmissionPartitionPool : IDisposable
{
    private readonly Func<SharpLinkAdmissionContext, string?> _selector;
    private readonly TimeProvider _timeProvider;
    private readonly AdmissionStateKernel _kernel;
    private readonly bool _ownsKernel;
    private readonly Lock _gate = new();
    private readonly Dictionary<AdmissionPartitionKey, AdmissionPartitionEntry> _entries = [];
    private SharpLinkPartitionAdmissionOptions _options;
    private AdmissionPartitionPolicyGeneration _currentPolicy;
    private List<AdmissionPartitionPolicyGeneration> _policies;
    private bool _hasIdleExpiryHint;
    private long _earliestIdleSince;
    private long _reclaimScanCount;
    private long _reclaimEntriesVisited;
    private int _disposed;

    internal AdmissionPartitionPool(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options,
        TimeProvider timeProvider)
        : this(selector, options, queueLimit: 0, timeProvider)
    {
    }

    internal AdmissionPartitionPool(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options,
        int queueLimit,
        TimeProvider timeProvider)
        : this(selector, options, timeProvider, new AdmissionStateKernel(timeProvider), ownsKernel: true)
    {
        _ = queueLimit;
    }

    internal AdmissionPartitionPool(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options,
        TimeProvider timeProvider,
        AdmissionStateKernel kernel)
        : this(selector, options, timeProvider, kernel, ownsKernel: false)
    {
    }

    private AdmissionPartitionPool(
        Func<SharpLinkAdmissionContext, string?> selector,
        SharpLinkPartitionAdmissionOptions options,
        TimeProvider timeProvider,
        AdmissionStateKernel kernel,
        bool ownsKernel)
    {
        _selector = selector;
        _options = options.CloneValidated();
        _timeProvider = timeProvider;
        _kernel = kernel;
        _ownsKernel = ownsKernel;
        _currentPolicy = new AdmissionPartitionPolicyGeneration(this, _options, sequence: 1);
        _policies = [_currentPolicy];
    }

    internal Action? AfterKeyResolvedBeforeEntryLockForTests { get; set; }

    internal Action? BeforeUpdateMutationForTests { get; set; }

    internal AdmissionPartitionPolicyGeneration CurrentPolicyForBinding
    {
        get
        {
            lock (_gate)
                return _currentPolicy;
        }
    }

    internal AdmissionPartitionPolicyGeneration AcquirePolicyForUpdate(
        AdmissionPartitionPolicyGeneration sourcePolicy,
        SharpLinkPartitionAdmissionOptions options,
        out AdmissionPartitionUpdate update)
    {
        ArgumentNullException.ThrowIfNull(sourcePolicy);
        ArgumentNullException.ThrowIfNull(options);
        if (!ReferenceEquals(sourcePolicy.Owner, this))
            throw new InvalidOperationException("Admission partition policy belongs to a different namespace.");

        var target = options.CloneValidated();
        AdmissionPartitionPolicyGeneration targetPolicy;
        if (sourcePolicy.Definition == AdmissionRuleStateDefinition.Create(target))
        {
            sourcePolicy.AddProgramReference();
            targetPolicy = sourcePolicy;
        }
        else
        {
            targetPolicy = new AdmissionPartitionPolicyGeneration(
                this,
                target,
                checked(sourcePolicy.Sequence + 1));
        }

        try
        {
            update = new AdmissionPartitionUpdate(this, sourcePolicy, targetPolicy, target);
            return targetPolicy;
        }
        catch
        {
            ReleasePolicyProgramReference(targetPolicy);
            throw;
        }
    }

    internal void AddPolicyProgramReference(AdmissionPartitionPolicyGeneration policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!ReferenceEquals(policy.Owner, this))
            throw new InvalidOperationException("Admission partition policy belongs to a different namespace.");
        policy.AddProgramReference();
    }

    internal void ReleasePolicyProgramReference(AdmissionPartitionPolicyGeneration policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!ReferenceEquals(policy.Owner, this))
            throw new InvalidOperationException("Admission partition policy belongs to a different namespace.");
        if (policy.ReleaseProgramReference() != 0)
            return;

        List<IDisposable>? dispose = null;
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
                CollectRetiredGenerationsLocked(entry, ref dispose);
            CollectRetiredPoliciesLocked();
        }
        DisposeStates(dispose);
    }

    internal bool IsPolicyEquivalent(SharpLinkPartitionAdmissionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        lock (_gate)
        {
            return _options.MaxPartitions == options.MaxPartitions &&
                   _options.IdleTimeout == options.IdleTimeout &&
                   AdmissionRuleStateDefinition.Create(_options) == AdmissionRuleStateDefinition.Create(options);
        }
    }

    internal void Release(AdmissionPartitionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.Dispose();
    }

    internal void CommitUpdate(
        AdmissionPartitionPolicyGeneration sourcePolicy,
        AdmissionPartitionPolicyGeneration targetPolicy,
        SharpLinkPartitionAdmissionOptions targetOptions)
    {
        ArgumentNullException.ThrowIfNull(sourcePolicy);
        ArgumentNullException.ThrowIfNull(targetPolicy);
        ArgumentNullException.ThrowIfNull(targetOptions);
        if (!ReferenceEquals(sourcePolicy.Owner, this) || !ReferenceEquals(targetPolicy.Owner, this))
            throw new InvalidOperationException("Admission partition policy belongs to a different namespace.");

        var target = targetOptions.CloneValidated();
        List<IDisposable>? dispose = null;
        List<PreparedEntryTransition>? prepared = null;
        List<AdmissionPartitionPolicyGeneration>? targetPolicies = null;

        lock (_gate)
        {
            if (_disposed != 0)
                throw new ObjectDisposedException(nameof(AdmissionPartitionPool));
            if (!ReferenceEquals(_currentPolicy, sourcePolicy))
                throw new InvalidOperationException(
                    "Admission partition update source policy is no longer current.");

            try
            {
                prepared = new List<PreparedEntryTransition>(_entries.Count);
                if (!ReferenceEquals(sourcePolicy, targetPolicy))
                {
                    targetPolicies = new List<AdmissionPartitionPolicyGeneration>(_policies.Count + 1);
                    targetPolicies.AddRange(_policies);
                    targetPolicies.Add(targetPolicy);
                }

                var generationCount = 0;
                foreach (var entry in _entries.Values)
                {
                    if (!ReferenceEquals(sourcePolicy, targetPolicy))
                    {
                        var transition = PrepareEntryTransitionLocked(entry, targetPolicy);
                        prepared.Add(transition);
                        generationCount = checked(generationCount +
                            (transition.TargetGenerations?.Count ?? entry.Generations.Count));
                    }
                    else
                    {
                        generationCount = checked(generationCount + entry.Generations.Count);
                    }
                }

                // Retired-generation cleanup can add at most one concurrency and one rate state per
                // runtime generation. Reserve that storage before the first live target mutation.
                dispose = new List<IDisposable>(checked(generationCount * 2));
                BeforeUpdateMutationForTests?.Invoke();
            }
            catch
            {
                DisposePreparedTransitions(prepared);
                throw;
            }

            // Everything above this point is fallible preparation only. Target generation lists,
            // policy lineage storage, and cleanup capacity are allocated before live mutation.
            _options = target;
            _currentPolicy = targetPolicy;
            if (targetPolicies is not null)
                _policies = targetPolicies;

            foreach (var transition in prepared)
                ApplyPreparedEntryTransitionLocked(transition);

            foreach (var entry in _entries.Values)
                CollectRetiredGenerationsLocked(entry, ref dispose);
            CollectRetiredPoliciesLocked();

            // Idle eligibility is preserved by the historical timestamp and the new target timeout.
            // Reclamation remains opportunistic on the next acquire/release rather than allocating
            // key/disposal work after the live policy mutation.
        }

        DisposeStates(dispose);
    }

    internal void GrantConcurrencyWaitersAfterTargetCommit()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
            {
                foreach (var generation in entry.Generations)
                    generation.Concurrency?.GrantWaitersAfterTargetCommit();
            }
        }
    }

    internal int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    internal long ReclaimScanCount
    {
        get { lock (_gate) return _reclaimScanCount; }
    }

    internal long ReclaimEntriesVisited
    {
        get { lock (_gate) return _reclaimEntriesVisited; }
    }

    internal int RuntimeGenerationCount
    {
        get
        {
            lock (_gate)
                return _entries.Values.Sum(static entry => entry.Generations.Count);
        }
    }

    internal int MaxPartitionsForTests
    {
        get
        {
            lock (_gate)
                return _options.MaxPartitions;
        }
    }

    internal TimeSpan IdleTimeoutForTests
    {
        get
        {
            lock (_gate)
                return _options.IdleTimeout;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        List<IDisposable>? dispose = null;
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
                CollectAllEntryStateLocked(entry, ref dispose);
            var count = _entries.Count;
            _entries.Clear();
            _hasIdleExpiryHint = false;
            _earliestIdleSince = 0;
            if (count != 0)
                SharpLinkTelemetry.AddAdmissionActivePartitions(-count);
        }
        DisposeStates(dispose);
        if (_ownsKernel)
            _kernel.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private PreparedEntryTransition PrepareEntryTransitionLocked(
        AdmissionPartitionEntry entry,
        AdmissionPartitionPolicyGeneration targetPolicy)
    {
        var target = targetPolicy.Options;
        var source = entry.Current;
        ResizableConcurrencyState? targetConcurrency = null;
        AdmissionRateState? targetRate = null;
        ResizableConcurrencyState? createdConcurrency = null;
        AdmissionRateState? createdRate = null;
        int? resizePermitLimit = null;

        try
        {
            if (target.Concurrency is { } concurrencyOptions)
            {
                if (source.Concurrency is { } sourceConcurrency)
                {
                    targetConcurrency = sourceConcurrency;
                    if (sourceConcurrency.PermitLimit != concurrencyOptions.PermitLimit)
                        resizePermitLimit = concurrencyOptions.PermitLimit;
                }
                else
                {
                    createdConcurrency = new ResizableConcurrencyState(
                        concurrencyOptions.PermitLimit,
                        _kernel);
                    targetConcurrency = createdConcurrency;
                }
            }

            if (target.RateLimit is not null)
            {
                var targetDefinition = AdmissionRateStateDefinition.Create(target.RateLimit);
                if (source.Rate is { } sourceRate && sourceRate.Definition == targetDefinition)
                {
                    targetRate = sourceRate;
                }
                else
                {
                    createdRate = AdmissionRateState.Create(target, _timeProvider, source.Rate);
                    targetRate = createdRate;
                }
            }

            AdmissionPartitionRuntimeGeneration? targetGeneration = null;
            List<AdmissionPartitionRuntimeGeneration>? targetGenerations = null;
            if (!ReferenceEquals(source.Policy, targetPolicy) ||
                !ReferenceEquals(source.Concurrency, targetConcurrency) ||
                !ReferenceEquals(source.Rate, targetRate))
            {
                targetGeneration = new AdmissionPartitionRuntimeGeneration(
                    AdmissionRuleRuntime.CreateBound(targetConcurrency, targetRate, "partition"),
                    targetConcurrency,
                    targetRate,
                    targetPolicy);
                targetGeneration.Entry = entry;
                targetGenerations = new List<AdmissionPartitionRuntimeGeneration>(entry.Generations.Count + 1);
                targetGenerations.AddRange(entry.Generations);
                targetGenerations.Add(targetGeneration);
            }

            return new PreparedEntryTransition(
                entry,
                source,
                targetGeneration,
                targetGenerations,
                targetRate,
                resizePermitLimit,
                createdConcurrency,
                createdRate);
        }
        catch
        {
            createdConcurrency?.Dispose();
            createdRate?.Dispose();
            throw;
        }
    }

    private AdmissionPartitionRuntimeGeneration CreateInitialGenerationLocked(
        AdmissionPartitionPolicyGeneration policy)
    {
        var options = policy.Options;
        ResizableConcurrencyState? concurrency = null;
        AdmissionRateState? rate = null;
        try
        {
            concurrency = options.Concurrency is { } concurrencyOptions
                ? new ResizableConcurrencyState(concurrencyOptions.PermitLimit, _kernel)
                : null;
            rate = options.RateLimit is not null
                ? AdmissionRateState.Create(options, _timeProvider)
                : null;
            return new AdmissionPartitionRuntimeGeneration(
                AdmissionRuleRuntime.CreateBound(concurrency, rate, "partition"),
                concurrency,
                rate,
                policy);
        }
        catch
        {
            concurrency?.Dispose();
            rate?.Dispose();
            throw;
        }
    }

    private AdmissionPartitionEntry CreateEntryForLivePoliciesLocked(
        AdmissionPartitionPolicyGeneration requestedPolicy)
    {
        AdmissionPartitionEntry? entry = null;
        try
        {
            foreach (var policy in _policies)
            {
                if (policy.ProgramReferences == 0 &&
                    !ReferenceEquals(policy, _currentPolicy) &&
                    !ReferenceEquals(policy, requestedPolicy))
                {
                    continue;
                }

                if (entry is null)
                {
                    entry = new AdmissionPartitionEntry(CreateInitialGenerationLocked(policy));
                    continue;
                }

                var transition = PrepareEntryTransitionLocked(entry, policy);
                ApplyPreparedEntryTransitionLocked(transition);
            }

            if (entry is null || FindGenerationLocked(entry, requestedPolicy) is null)
            {
                throw new InvalidOperationException(
                    "Captured admission partition policy is no longer part of the namespace lineage.");
            }
            if (!ReferenceEquals(entry.Current.Policy, _currentPolicy))
            {
                throw new InvalidOperationException(
                    "New admission partition entry did not converge to the current policy generation.");
            }
            return FinalizeNewEntryLocked(entry);
        }
        catch
        {
            if (entry is not null)
            {
                List<IDisposable>? dispose = null;
                CollectAllEntryStateLocked(entry, ref dispose);
                DisposeStates(dispose);
            }
            throw;
        }
    }

    private static AdmissionPartitionRuntimeGeneration? FindGenerationLocked(
        AdmissionPartitionEntry entry,
        AdmissionPartitionPolicyGeneration policy)
    {
        if (ReferenceEquals(entry.Current.Policy, policy))
            return entry.Current;
        foreach (var generation in entry.Generations)
            if (ReferenceEquals(generation.Policy, policy))
                return generation;
        return null;
    }

    private static void ApplyPreparedEntryTransitionLocked(PreparedEntryTransition transition)
    {
        if (transition.Source.Rate is { } sourceRate &&
            !ReferenceEquals(sourceRate, transition.TargetRate))
        {
            sourceRate.CommitTransitionTo(transition.TargetRate);
        }

        if (transition.ResizePermitLimit is { } permitLimit)
            transition.Source.Concurrency!.Resize(permitLimit);

        if (transition.TargetGeneration is { } targetGeneration)
        {
            transition.Source.Retired = true;
            transition.Entry.Current = targetGeneration;
            transition.Entry.Generations = transition.TargetGenerations!;
        }
    }

    private void CollectIdleEntriesLocked(
        long now,
        bool stopAfterOne,
        ref List<IDisposable>? dispose)
    {
        _reclaimScanCount++;
        List<AdmissionPartitionKey>? keys = null;
        foreach (var pair in _entries)
        {
            _reclaimEntriesVisited++;
            if (pair.Value.References != 0 || !pair.Value.IsIdle ||
                _timeProvider.GetElapsedTime(pair.Value.IdleSince, now) < _options.IdleTimeout)
                continue;
            (keys ??= []).Add(pair.Key);
            if (stopAfterOne)
                break;
        }
        if (keys is not null)
            foreach (var key in keys)
            {
                var entry = _entries[key];
                CollectAllEntryStateLocked(entry, ref dispose);
                _entries.Remove(key);
                SharpLinkTelemetry.AddAdmissionActivePartitions(-1);
            }
        RecomputeIdleExpiryHintLocked(now);
    }

    private void RecomputeIdleExpiryHintLocked(long now)
    {
        var hasIdle = false;
        var earliest = 0L;
        var longest = TimeSpan.Zero;
        foreach (var entry in _entries.Values)
        {
            if (entry.References != 0 || !entry.IsIdle)
                continue;
            var elapsed = _timeProvider.GetElapsedTime(entry.IdleSince, now);
            if (!hasIdle || elapsed > longest)
            {
                hasIdle = true;
                earliest = entry.IdleSince;
                longest = elapsed;
            }
        }
        _hasIdleExpiryHint = hasIdle;
        _earliestIdleSince = hasIdle ? earliest : 0;
    }

    private static void CollectRetiredGenerationsLocked(
        AdmissionPartitionEntry entry,
        ref List<IDisposable>? dispose)
    {
        for (var index = entry.Generations.Count - 1; index >= 0; index--)
        {
            var generation = entry.Generations[index];
            if (!generation.Retired ||
                generation.References != 0 ||
                generation.Policy.ProgramReferences != 0)
            {
                continue;
            }

            entry.Generations.RemoveAt(index);
            if (generation.Concurrency is { } concurrency &&
                !ContainsConcurrencyState(entry.Generations, concurrency))
            {
                (dispose ??= []).Add(concurrency);
            }
            if (generation.Rate is { } rate &&
                !ContainsRateState(entry.Generations, rate))
            {
                (dispose ??= []).Add(rate);
            }
        }
    }

    private static bool ContainsConcurrencyState(
        List<AdmissionPartitionRuntimeGeneration> generations,
        ResizableConcurrencyState state)
    {
        foreach (var generation in generations)
            if (ReferenceEquals(generation.Concurrency, state))
                return true;
        return false;
    }

    private static bool ContainsRateState(
        List<AdmissionPartitionRuntimeGeneration> generations,
        AdmissionRateState state)
    {
        foreach (var generation in generations)
            if (ReferenceEquals(generation.Rate, state))
                return true;
        return false;
    }

    private void CollectRetiredPoliciesLocked()
    {
        for (var index = _policies.Count - 1; index >= 0; index--)
        {
            var policy = _policies[index];
            if (ReferenceEquals(policy, _currentPolicy) ||
                policy.ProgramReferences != 0 ||
                ContainsPolicyGenerationLocked(policy))
            {
                continue;
            }
            _policies.RemoveAt(index);
        }
    }

    private bool ContainsPolicyGenerationLocked(AdmissionPartitionPolicyGeneration policy)
    {
        foreach (var entry in _entries.Values)
            foreach (var generation in entry.Generations)
                if (ReferenceEquals(generation.Policy, policy))
                    return true;
        return false;
    }

    private static void CollectAllEntryStateLocked(
        AdmissionPartitionEntry entry,
        ref List<IDisposable>? dispose)
    {
        var states = new HashSet<IDisposable>(ReferenceEqualityComparer.Instance);
        foreach (var generation in entry.Generations)
        {
            if (generation.Concurrency is not null)
                states.Add(generation.Concurrency);
            if (generation.Rate is not null)
                states.Add(generation.Rate);
        }
        foreach (var state in states)
            (dispose ??= []).Add(state);
        entry.Generations.Clear();
    }

    private static void DisposePreparedTransitions(List<PreparedEntryTransition>? prepared)
    {
        if (prepared is null)
            return;
        foreach (var transition in prepared)
        {
            transition.CreatedConcurrency?.Dispose();
            transition.CreatedRate?.Dispose();
        }
    }

    private static void DisposeStates(List<IDisposable>? states)
    {
        if (states is null)
            return;
        foreach (var state in states)
            state.Dispose();
    }

    private readonly record struct AdmissionPartitionKey(string? Value, bool IsDefault)
    {
        internal static AdmissionPartitionKey Default { get; } = new(null, true);
        internal static AdmissionPartitionKey ForUser(string value) => new(value, false);
    }

    private sealed record PreparedEntryTransition(
        AdmissionPartitionEntry Entry,
        AdmissionPartitionRuntimeGeneration Source,
        AdmissionPartitionRuntimeGeneration? TargetGeneration,
        List<AdmissionPartitionRuntimeGeneration>? TargetGenerations,
        AdmissionRateState? TargetRate,
        int? ResizePermitLimit,
        ResizableConcurrencyState? CreatedConcurrency,
        AdmissionRateState? CreatedRate);
}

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
