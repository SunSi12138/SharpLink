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

/// <summary>Starts a generated Server Unary chain, when configured.</summary>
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

/// <summary>Calls the generated Unary terminal without a per-call delegate.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IRpcGeneratedUnaryTerminal<TRequest, TResponse>
{
    /// <summary>Enters the original RPC operation using the supplied payload.</summary>
    ValueTask<TResponse> InvokeAsync(TRequest request);
}

/// <summary>The immutable, instance-wide Unary chain passed to generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RpcGeneratedUnaryInterceptors
{
    private readonly UnaryInterceptorStage[] _stages;
    private readonly UnaryInterceptorStage[] _acknowledgementStages;
    private readonly bool _detachedResults;
    private readonly ConcurrentDictionary<CallShape, UnaryInterceptorStage[]>? _plans;
    private readonly ConditionalWeakTable<Type, ConditionalWeakTable<Type, UnaryInterceptorStage[]>>? _collectiblePlans;
    private sealed class NoResponse;
    private readonly record struct CallShape(Type Request, Type Response);

    internal RpcGeneratedUnaryInterceptors(UnaryInterceptorStage[] stages, bool detachedResults = false,
        RpcGeneratedUnaryInterceptors? previous = null)
    {
        _stages = stages;
        // An ACK has no business response. Omit response-only stages altogether, even for an ACK with a request payload.
        _acknowledgementStages = Array.Exists(stages, static stage => stage.IsResponseOnly)
            ? Array.FindAll(stages, static stage => !stage.IsResponseOnly) : stages;
        _detachedResults = detachedResults;
        if (Array.Exists(stages, static stage => stage.IsClosed))
        {
            _plans = new();
            _collectiblePlans = new();
            // Rebuild known ordinary plans before publishing. Newly observed and collectible
            // shapes are resolved on first use; collectible Type keys are never held strongly.
            if (previous?._plans is { } plans)
                foreach (var shape in plans.Keys)
                    _plans[shape] = BuildPlan(shape);
        }
    }

    /// <summary>Runs the registered chain with the generated request and terminal types.</summary>
    public ValueTask<TResponse> InvokeAsync<TRequest, TResponse, TTerminal>(
        TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        var stages = ChoosePlan(typeof(TRequest), context.Method.HasResponsePayload ? typeof(TResponse) : typeof(NoResponse));
        if (stages.Length != 0)
            return UnaryStageLease<TRequest, TResponse, TTerminal>.Run(request: request, stages: stages,
                context: context, terminal: terminal, detachedResults: _detachedResults);
        context.EnsureProgress();
        return terminal.InvokeAsync(request);
    }

    private UnaryInterceptorStage[] ChoosePlan(Type request, Type response)
    {
        if (_plans is not { } plans)
            return response == typeof(NoResponse) ? _acknowledgementStages : _stages;

        if (!request.IsCollectible && !response.IsCollectible)
        {
            var shape = new CallShape(request, response);
            return plans.GetOrAdd(shape, static (key, current) => current.BuildPlan(key), this);
        }

        var requests = _collectiblePlans!;
        var responses = requests.GetValue(request, static _ => new());
        return responses.TryGetValue(response, out var cached)
            ? cached : responses.GetValue(response, key => BuildPlan(new CallShape(request, key)));
    }

    private UnaryInterceptorStage[] BuildPlan(CallShape shape)
    {
        var hasResponse = shape.Response != typeof(NoResponse);
        return Array.FindAll(hasResponse ? _stages : _acknowledgementStages,
            stage => stage.Matches(shape.Request, hasResponse ? shape.Response : null));
    }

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
