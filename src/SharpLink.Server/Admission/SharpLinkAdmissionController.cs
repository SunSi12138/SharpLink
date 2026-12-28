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
        ServerCallCancellationState? queuedPlainCall = null,
        ServerCallCancellationState? deferredInvocation = null)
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
        {
            if (queuedPlainCall is not null)
            {
                queuedPlainCall.BindLogicalAdmission(_kernel);
                return ValueTask.FromResult(AdmissionDecision.AcceptBoundLogicalPermit());
            }
            return ValueTask.FromResult(AdmissionDecision.Accept(
                new AdmissionLease(_kernel, Array.Empty<RateLimitLease?>(), partition: null)));
        }

        AdmissionLease? lease = null;
        var boundPermit = false;
        if (!triedPartitionSlot && (request is null
            ? AdmissionSingleSlot.TryAcquire(_kernel, singleRule!.SingleSlot, null, null,
                ref partition, queuedPlainCall, out lease, out boundPermit, out failedSlot)
            : request.TryAcquire(_kernel, out lease, out failedSlot)))
        {
            return ValueTask.FromResult(boundPermit
                ? AdmissionDecision.AcceptBoundLogicalPermit()
                : AdmissionDecision.Accept(lease!));
        }

        if (!allowQueue || !CanQueueCalls)
        {
            request?.Dispose();
            return ValueTask.FromResult(AdmissionDecision.Reject(failedSlot.Reason, failedSlot.Scope));
        }

        if (!_kernel.TryReserveQueue(retainedBytes, _maxQueuedCalls, _maxQueuedBytes, out var queueReason))
        {
            request?.Dispose();
            return ValueTask.FromResult(queueReason == "draining"
                ? AdmissionDecision.Reject(queueReason, SharpLinkErrorCode.Unavailable)
                : AdmissionDecision.Reject(queueReason));
        }

        if (deferredInvocation is not null)
            cancellationToken = BeginQueuedInvocation(deferredInvocation, request, retainedBytes);

        if (queuedPlainCall is not null && partition is null && request is null && singleRule is not null &&
            ReferenceEquals(_timeProvider, TimeProvider.System) &&
            (failedSlot.Limiter is AdmissionRateState ||
                (failedSlot.Limiter is ResizableConcurrencyState concurrency && concurrency.IsOwnedBy(_kernel))))
        {
            return PublishSingleNativeWait(failedSlot, retainedBytes, deadline, cancellationToken,
                queuedPlainCall.CaptureLease(queuedPlainCall.RequestId));
        }

        // Keep failure before queue accounting and borrow the immutable rule's descriptors.
        request ??= singleRule!.CreateSingleUnpartitionedRequest();
        return WaitForAdmissionAsync(
            request,
            failedSlot,
            retainedBytes,
            deadline,
            cancellationToken,
            queuedPlainCall);
    }

    internal void StopAccepting() => _kernel.StopAccepting();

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

        var staticCount = (_global?.SlotCount ?? 0) + (contract?.SlotCount ?? 0) + (method?.SlotCount ?? 0);
        if (staticCount == 1 && partition is null)
        {
            singleRule = _global is { SlotCount: 1 } ? _global :
                contract is { SlotCount: 1 } ? contract : method!;
            return null;
        }
        if (partition is null)
        {
            if (staticCount == 0)
                return null;
            return (method ?? contract ?? _global)!.CreateUnpartitionedMultiSlotRequest(
                staticCount, _global, contract, method);
        }

        // Only one already-owned nonempty static slice can be borrowed with the raw pin.
        var prefix = method ?? contract ?? _global;
        var partitionSlotCount = partition.Runtime.SlotCount;
        if (staticCount > 0 && partitionSlotCount > 0 && prefix!.SlotCount == staticCount)
            return prefix.CreateMixedPartitionRequest(partition);

        var total = staticCount + partitionSlotCount;
        var slots = total == 0 ? Array.Empty<AdmissionLimiterSlot>() : new AdmissionLimiterSlot[total];
        var count = 0;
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

    // Plain unary calls without a user/wire cancellation token defer creating or
    // attaching queue cancellation until they actually reserve a queue slot.
    internal bool CanDeferPlainUnaryQueueCancellation => CanQueueCalls;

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
