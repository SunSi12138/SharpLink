using System.ComponentModel;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

/// <summary>Projects a generated Client request to its business argument types.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRpcGeneratedUnaryClientRequest<TWire>
{
    /// <summary>Invokes the chain with a generated projection, retaining the original wire codec.</summary>
    ValueTask<TResponse> InterceptAsync<TResponse, TTerminal>(RpcGeneratedUnaryInterceptors chain,
        TWire request, SharpLinkUnaryCallContext context, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TWire, TResponse>;
}

/// <summary>Starts a generated Server typed call chain, when configured.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRpcGeneratedUnaryServerBridge
{
    /// <summary>Whether this Server has a Unary chain to invoke.</summary>
    bool HasUnaryInterceptors { get; }

    /// <summary>Runs the registered chain and returns its typed result.</summary>
    ValueTask<TResponse> InvokeUnary<TRequest, TResponse, TTerminal>(in RpcMethodDescriptor method, TRequest request,
        CancellationToken cancellationToken, in RpcGeneratedEntryDeadline deadline,
        TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>;
}

/// <summary>Calls the generated terminal without a per-call delegate.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRpcGeneratedUnaryTerminal<TRequest, TResponse>
{
    /// <summary>Enters the original RPC operation using the supplied payload.</summary>
    ValueTask<TResponse> InvokeAsync(TRequest request);
}

/// <summary>The immutable, instance-wide typed interceptor configuration passed to generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed partial class RpcGeneratedUnaryInterceptors
{
    private readonly UnaryInterceptorStage[] _stages;
    private readonly UnaryInterceptorStage[] _acknowledgementStages;
    private readonly bool _detachedResults;
    private readonly ConcurrentDictionary<CallShape, UnaryInterceptorStage[]>? _plans;
    private readonly ConditionalWeakTable<Type, ConditionalWeakTable<Type, UnaryInterceptorStage[]>>? _collectiblePlans;
    private readonly ConditionalWeakTable<Type, ConditionalWeakTable<Type, UnaryInterceptorStage[]>>? _collectibleLegacyPlans;
    private readonly UnaryInterceptorStage[] _nonUnaryStages;
    private readonly UnaryInterceptorStage[] _nonUnaryAcknowledgementStages;
    private sealed class NoResponse;
    private readonly record struct CallShape(Type Request, Type Response, bool IncludeLegacy);

    internal RpcGeneratedUnaryInterceptors(UnaryInterceptorStage[] stages, bool detachedResults = false,
        RpcGeneratedUnaryInterceptors? previous = null)
    {
        _stages = Array.Exists(stages, static stage => stage.Messages != default)
            ? Array.FindAll(stages, static stage => stage.Messages == default) : stages;
        _acknowledgementStages = WithoutResponseStages(_stages);
        _nonUnaryStages = Array.Exists(_stages, static stage => stage.IsLegacyUnary)
            ? Array.FindAll(_stages, static stage => !stage.IsLegacyUnary) : _stages;
        _nonUnaryAcknowledgementStages = ReferenceEquals(_nonUnaryStages, _stages)
            ? _acknowledgementStages : WithoutResponseStages(_nonUnaryStages);
        _requestMessages = MessagePlan.Create(stages, UnaryInterceptorStage.MessageDirection.Request);
        _responseMessages = MessagePlan.Create(stages, UnaryInterceptorStage.MessageDirection.Response);
        _detachedResults = detachedResults;
        if (Array.Exists(_stages, static stage => stage.IsClosed))
        {
            _plans = new();
            _collectiblePlans = new();
            if (!ReferenceEquals(_stages, _nonUnaryStages))
                _collectibleLegacyPlans = new();
            // Rebuild known ordinary plans before publishing. Newly observed and collectible
            // shapes are resolved on first use; collectible Type keys are never held strongly.
            if (previous?._plans is { } plans)
                foreach (var shape in plans.Keys)
                    _plans[shape] = BuildPlan(shape);
        }
        else
        {
            var all = _stages;
            var ack = _acknowledgementStages;
            var nonUnary = _nonUnaryStages;
            var nonUnaryAck = _nonUnaryAcknowledgementStages;
            _stages = UnaryInterceptorStage.GroupRequests(all);
            _acknowledgementStages = ReferenceEquals(ack, all)
                ? _stages : UnaryInterceptorStage.GroupRequests(ack);
            _nonUnaryStages = ReferenceEquals(nonUnary, all)
                ? _stages : UnaryInterceptorStage.GroupRequests(nonUnary);
            _nonUnaryAcknowledgementStages = ReferenceEquals(nonUnaryAck, ack)
                ? _acknowledgementStages : ReferenceEquals(nonUnaryAck, nonUnary)
                    ? _nonUnaryStages : UnaryInterceptorStage.GroupRequests(nonUnaryAck);
        }
    }

    /// <summary>Runs the registered chain with the generated request and terminal types.</summary>
    public ValueTask<TResponse> InvokeAsync<TRequest, TResponse, TTerminal>(
        TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        var method = context.Method;
        var stages = ChooseCallPlan<TRequest, TResponse>(in method);
        if (stages.Length != 0)
        {
            if (!method.HasResponsePayload && typeof(TResponse) != typeof(SharpLinkNoResponse))
                return RunWithoutResponseAsync<TRequest, TResponse, TTerminal>(request, context, terminal, stages);
            // Keep a distinct execution context for each outer response hook in longer chains.
            if (method.HasResponsePayload && stages.Length == 1 && stages[0].IsResponseOnly)
                return _detachedResults
                    ? RunClientResponseOnly<TRequest, TResponse, TTerminal>(stages[0], request, context, terminal)
                    : RunServerResponseOnly<TRequest, TResponse, TTerminal>(stages[0], request, context, terminal);
            return UnaryStageLease<TRequest, TResponse, TTerminal>.Run(stages, request,
                context, terminal, _detachedResults);
        }
        context.EnsureProgress();
        return terminal.InvokeAsync(request);
    }

    /// <summary>Checks the captured typed route before constructing a user-defined request projection.</summary>
    /// <remarks>When no stage matches, the generator continues with the original wire request.</remarks>
    public bool ShouldProjectClientRequest<TRequest, TResponse>(SharpLinkUnaryCallContext context)
    {
        if (HasCallInterceptors<TRequest, TResponse>(context.Method))
            return true;
        context.EnsureProgress();
        return false;
    }

    internal bool HasCallInterceptors<TRequest, TResponse>(in RpcMethodDescriptor method)
        => ChooseCallPlan<TRequest, TResponse>(in method).Length != 0;

    private UnaryInterceptorStage[] ChooseCallPlan<TRequest, TResponse>(in RpcMethodDescriptor method)
    {
        var includeLegacy = method.Kind == RpcMethodKind.Unary && !ReferenceEquals(_stages, _nonUnaryStages);
        return ChoosePlan(typeof(TRequest), method.HasResponsePayload ? typeof(TResponse) : typeof(NoResponse), includeLegacy);
    }

    private UnaryInterceptorStage[] ChoosePlan(Type request, Type response, bool includeLegacy)
    {
        if (_plans is not { } plans)
            return GetCallStages(response != typeof(NoResponse), includeLegacy);

        var shape = new CallShape(request, response, includeLegacy);
        if (!request.IsCollectible && !response.IsCollectible)
            return plans.GetOrAdd(shape, static (key, current) => current.BuildPlan(key), this);

        var requests = includeLegacy ? _collectibleLegacyPlans! : _collectiblePlans!;
        var responses = requests.GetValue(request, static _ => new());
        return responses.TryGetValue(response, out var cached) ? cached : AddCollectiblePlan(responses, shape);
    }

    // Keep the closure for a weak-cache miss out of the ordinary shape lookup.
    private UnaryInterceptorStage[] AddCollectiblePlan(ConditionalWeakTable<Type, UnaryInterceptorStage[]> plans, CallShape shape)
        => plans.GetValue(shape.Response, _ => BuildPlan(shape));

    private UnaryInterceptorStage[] BuildPlan(CallShape shape)
    {
        var hasResponse = shape.Response != typeof(NoResponse);
        return UnaryInterceptorStage.GroupRequests(Array.FindAll(GetCallStages(hasResponse, shape.IncludeLegacy),
            stage => stage.Matches(shape.Request, hasResponse ? shape.Response : null)));
    }

    private static UnaryInterceptorStage[] WithoutResponseStages(UnaryInterceptorStage[] stages)
        => Array.Exists(stages, static stage => stage.IsResponseOnly)
            ? Array.FindAll(stages, static stage => !stage.IsResponseOnly) : stages;

    private UnaryInterceptorStage[] GetCallStages(bool hasResponse, bool includeLegacy)
        => includeLegacy
            ? (hasResponse ? _stages : _acknowledgementStages)
            : (hasResponse ? _nonUnaryStages : _nonUnaryAcknowledgementStages);

    internal bool HasCallInterceptors(in RpcMethodDescriptor method)
        => GetCallStages(method.HasResponsePayload, method.Kind == RpcMethodKind.Unary).Length != 0;

    internal bool AppliesTo(in RpcMethodDescriptor method)
        => HasCallInterceptors(in method) || (method.HasClientStreams && _requestMessages is not null) ||
           (method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming && _responseMessages is not null);

    private async ValueTask<TResponse> RunWithoutResponseAsync<TRequest, TResponse, TTerminal>(
        TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal, UnaryInterceptorStage[] stages)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        await UnaryStageLease<TRequest, SharpLinkNoResponse, NoResponseTerminal<TRequest, TResponse, TTerminal>>
            .Run(stages, request, context, new(terminal), _detachedResults).ConfigureAwait(false);
        return default!;
    }

    private readonly struct NoResponseTerminal<TRequest, TResponse, TTerminal>(TTerminal terminal)
        : IRpcGeneratedUnaryTerminal<TRequest, SharpLinkNoResponse>
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        public async ValueTask<SharpLinkNoResponse> InvokeAsync(TRequest request)
        {
            await terminal.InvokeAsync(request).ConfigureAwait(false);
            return default;
        }
    }

    private static ValueTask<TResponse> RunClientResponseOnly<TRequest, TResponse, TTerminal>(
        UnaryInterceptorStage stage, TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        var launch = new ClientResponseOnlyLaunch<TRequest, TResponse, TTerminal>(stage, request, context, terminal);
        AsyncValueTaskMethodBuilder<TResponse>.Create().Start(ref launch);
        return launch.Result;
    }

    private struct ClientResponseOnlyLaunch<TRequest, TResponse, TTerminal>(
        UnaryInterceptorStage stage, TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal)
        : IAsyncStateMachine
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        internal ValueTask<TResponse> Result;

        public void MoveNext()
        {
            try
            {
                if (context.CancellationToken.CanBeCanceled ||
                    (context.Call.Clock is not null && context.Call.Deadline.HasValue) ||
                    context.Call.Authentication?.ExpiresAt.HasValue == true)
                {
                    context.EnsureProgress();
                }

                // Run both the terminal and its synchronous result access inside
                // their own context. A client hook observes its caller's ambient.
                var invocation = new ClientTerminalLaunch<TRequest, TResponse, TTerminal>(request, terminal);
                AsyncValueTaskMethodBuilder<TResponse>.Create().Start(ref invocation);
                if (!invocation.IsPending)
                {
                    Result = new(ApplyResponseOnlyStage(stage, invocation.Value, context));
                    return;
                }
                Result = ClientResponseOnlyObserver<TResponse>.Attach(
                    stage, invocation.Pending, context, invocation.TerminalContext);
            }
            catch (Exception failure)
            {
                Result = ClientResponseOnlyObserver<TResponse>.Failed(failure);
            }
        }

        public void SetStateMachine(IAsyncStateMachine stateMachine) => throw new InvalidOperationException();
    }

    private struct ClientTerminalLaunch<TRequest, TResponse, TTerminal>(TRequest request, TTerminal terminal)
        : IAsyncStateMachine
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        internal TResponse Value = default!;
        internal bool IsPending;
        internal ValueTask<TResponse> Pending;
        internal ExecutionContext? TerminalContext;

        public void MoveNext()
        {
            var pending = terminal.InvokeAsync(request);
            if (pending.IsCompleted)
            {
                Value = pending.GetAwaiter().GetResult();
                return;
            }
            IsPending = true;
            Pending = pending;
            TerminalContext = ExecutionContext.Capture();
        }

        public void SetStateMachine(IAsyncStateMachine stateMachine) => throw new InvalidOperationException();
    }

    private static ValueTask<TResponse> RunServerResponseOnly<TRequest, TResponse, TTerminal>(
        UnaryInterceptorStage stage, TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        var launch = new ServerResponseOnlyLaunch<TRequest, TResponse, TTerminal>(stage, request, context, terminal);
        AsyncValueTaskMethodBuilder<TResponse>.Create().Start(ref launch);
        return launch.Result;
    }

    private struct ServerResponseOnlyLaunch<TRequest, TResponse, TTerminal>(
        UnaryInterceptorStage stage, TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal)
        : IAsyncStateMachine
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        internal ValueTask<TResponse> Result;

        public void MoveNext()
        {
            if (context.CancellationToken.CanBeCanceled ||
                (context.Call.Clock is not null && context.Call.Deadline.HasValue) ||
                context.Call.Authentication?.ExpiresAt.HasValue == true)
            {
                context.EnsureProgress();
            }

            // Keep synchronous AsyncLocal writes by the handler out of the response hook,
            // including when the handler returns an incomplete operation.
            var invocation = new TerminalLaunch<TRequest, TResponse, TTerminal>(request, terminal);
            AsyncValueTaskMethodBuilder<TResponse>.Create().Start(ref invocation);
            var pending = invocation.Result;
            if (pending.IsCompleted)
            {
                Result = new ValueTask<TResponse>(ApplyResponseOnlyStage(stage, pending.GetAwaiter().GetResult(), context));
                return;
            }
            Result = AwaitServerResponseOnlyAsync(stage, pending, context);
        }

        public void SetStateMachine(IAsyncStateMachine stateMachine) => throw new InvalidOperationException();
    }

    [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<TResponse> AwaitServerResponseOnlyAsync<TResponse>(
        UnaryInterceptorStage stage, ValueTask<TResponse> pending, SharpLinkUnaryCallContext context)
        => ApplyResponseOnlyStage(stage, await pending.ConfigureAwait(false), context);

    internal static TResponse ApplyResponseOnlyStage<TResponse>(
        UnaryInterceptorStage stage, TResponse result, SharpLinkUnaryCallContext context)
    {
        if (context.CancellationToken.IsCancellationRequested ||
            (context.Call.Deadline.HasValue && context.Call.Clock is { } clock && context.Call.Deadline.IsExpired(clock)))
            return result;
        return stage.Transform(result, context);
    }

    private struct TerminalLaunch<TRequest, TResponse, TTerminal>(TRequest request, TTerminal terminal)
        : IAsyncStateMachine
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        internal ValueTask<TResponse> Result;
        public void MoveNext()
        {
            // Both status and result access can run application code. Keep them in the
            // handler's context, observing a single completion decision before consumption.
            var pending = terminal.InvokeAsync(request);
            Result = pending.IsCompleted
                ? new ValueTask<TResponse>(pending.GetAwaiter().GetResult())
                : AwaitTerminalAsync(pending);
        }

        [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<TResponse> AwaitTerminalAsync(ValueTask<TResponse> pending)
            => await pending.ConfigureAwait(false);

        public void SetStateMachine(IAsyncStateMachine stateMachine) => throw new InvalidOperationException();
    }

    /// <summary>Waits for a completion-only operation without creating a wire payload.</summary>
    public static async ValueTask<SharpLinkNoResponse> ReadCompletionAsync(ValueTask completion)
    {
        await completion.ConfigureAwait(false);
        return default;
    }

    /// <summary>Consumes the completion marker without serializing it.</summary>
    public static async ValueTask WriteCompletionAsync(ValueTask<SharpLinkNoResponse> completion)
        => _ = await completion.ConfigureAwait(false);

    /// <summary>Projects an acknowledgement into the Unary result slot without adding a wire payload.</summary>
    public static async ValueTask<byte> ReadAcknowledgementAsync(ValueTask completion)
    {
        await completion.ConfigureAwait(false);
        return 0;
    }

    /// <summary>Consumes the projected acknowledgement without serializing it.</summary>
    public static async ValueTask WriteAcknowledgementAsync(ValueTask<byte> completion)
        => _ = await completion.ConfigureAwait(false);
}
