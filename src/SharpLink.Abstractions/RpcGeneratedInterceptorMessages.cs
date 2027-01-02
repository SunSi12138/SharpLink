using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions.Generated;

public sealed partial class RpcGeneratedUnaryInterceptors
{
    private readonly MessagePlan? _requestMessages;
    private readonly MessagePlan? _responseMessages;

    internal bool HasRequestMessages => _requestMessages is not null;
    internal bool HasResponseMessages => _responseMessages is not null;

    // A client-owned replacement enumerator must arbitrate its own disposal.
    // Give it the same immutable, type-filtered plan without a second iterator.
    internal ReadOnlyMemory<UnaryInterceptorStage> ResponseMessageStages<T>()
        => _responseMessages?.For(typeof(T));

    /// <summary>Applies request-item hooks in registration order, without buffering items ahead.</summary>
    public IAsyncEnumerable<T> InterceptRequestMessages<T>(IAsyncEnumerable<T> source, SharpLinkUnaryCallContext context,
        bool payloadNullable)
        // Older proxies rely on the sink to reject a missing source and stop sibling producers.
        // Wrapping null would defer the failure until enumeration of this direction alone.
        => source is not null && _requestMessages?.For(typeof(T)) is { Length: > 0 } stages
            ? EnumerateMessages(source, context, stages, response: false, payloadNullable) : source!;

    /// <summary>Applies response-item hooks in reverse registration order, without buffering items ahead.</summary>
    internal IAsyncEnumerable<T> InterceptResponseMessages<T>(IAsyncEnumerable<T> source, SharpLinkUnaryCallContext context)
        => _responseMessages?.For(typeof(T)) is { Length: > 0 } stages
            ? EnumerateMessages(source, context, stages, response: true, payloadNullable: context.Method.ResponseNullable) : source;

    private static async IAsyncEnumerable<T> EnumerateMessages<T>(IAsyncEnumerable<T> source,
        SharpLinkUnaryCallContext context, UnaryInterceptorStage[] stages, bool response, bool payloadNullable,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // An await-foreach reads Current immediately after a successful move.
        // Both the enumerator factory and the move can outlive cancellation.
        EnsureMessageProgress(context, cancellationToken);
        var reader = source.GetAsyncEnumerator(cancellationToken);
        var reading = false;
        try
        {
            while (true)
            {
                reading = true;
                EnsureMessageProgress(context, cancellationToken);
                var moved = await reader.MoveNextAsync().ConfigureAwait(false);
                EnsureMessageProgress(context, cancellationToken);
                if (!moved)
                {
                    reading = false;
                    yield break;
                }

                var item = TransformMessage(reader.Current, context, stages, response, payloadNullable, cancellationToken);
                reading = false;
                yield return item;
            }
        }
        finally
        {
            try { await reader.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (reading)
            {
                // Preserve the read failure. On EOF or abandonment the cleanup
                // failure itself remains observable to the stream owner.
                ThreadPool.UnsafeQueueUserWorkItem(static name =>
                {
                    try { Trace.TraceError("Intercepted message source disposal failed: {0}", name); }
                    catch (Exception) { /* Diagnostics cannot replace the read failure. */ }
                }, error.GetType().Name, preferLocal: false);
            }
        }
    }

    internal static T TransformMessage<T>(T value, in SharpLinkUnaryCallContext context,
        ReadOnlySpan<UnaryInterceptorStage> stages, bool response, bool payloadNullable, CancellationToken cancellationToken)
    {
        EnsureMessageProgress(context, cancellationToken);
        foreach (var stage in stages)
        {
            value = response ? stage.Transform(value, context) : stage.TransformRequest(value, context);
            EnsureMessageProgress(context, cancellationToken);
        }
        if (!payloadNullable && default(T) is null && value is null)
            throw new SharpLinkException(response ? SharpLinkErrorCode.Internal : SharpLinkErrorCode.InvalidArgument,
                "A non-nullable intercepted stream item was null.");
        return value;
    }

    private static void EnsureMessageProgress(in SharpLinkUnaryCallContext context, CancellationToken cancellationToken)
    {
        // A message does not re-admit its call. Preserve the original deadline
        // and call token as well as the individual stream's cancellation.
        context.EnsureProgress(recheckAuthentication: false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private sealed class MessagePlan(UnaryInterceptorStage[] stages, bool response)
    {
        private readonly ConditionalWeakTable<Type, UnaryInterceptorStage[]>? _plans =
            Array.Exists(stages, static s => s.IsClosed) ? new() : null;

        internal static MessagePlan? Create(UnaryInterceptorStage[] stages, UnaryInterceptorStage.MessageDirection direction)
        {
            var items = Array.FindAll(stages, stage => stage.Messages == direction);
            if (items.Length == 0)
                return null;
            var response = direction == UnaryInterceptorStage.MessageDirection.Response;
            if (response)
                Array.Reverse(items);
            return new MessagePlan(items, response);
        }

        internal UnaryInterceptorStage[] For(Type item)
        {
            if (_plans is not { } plans)
                return stages;
            return plans.TryGetValue(item, out var cached) ? cached : plans.GetValue(item, Build);
        }

        private UnaryInterceptorStage[] Build(Type item)
            => Array.FindAll(stages, stage => stage.Matches(item, response ? item : null));
    }
}
