using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private IAsyncEnumerable<TResponse> InvokeServerStreamingCore<TRequest, TResponse>(RpcMethodDescriptor method,
        TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control, CancellationToken cancellationToken)
    {
        if (control.TypedInterceptors is { } chain && chain.HasCallInterceptors(in method))
            return EnumerateTypedOutputAsync(chain, method, request, requestCodec, responseCodec,
                default(RpcNoClientStreams), control, cancellationToken);
        var source = InvokeServerStreamingTransport(method, request, requestCodec, responseCodec, control, cancellationToken);
        return InterceptClientOutput(source, method, control, cancellationToken);
    }

    private IAsyncEnumerable<TResponse> InvokeDuplexStreamingCore<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, TStreams streams,
        ResolvedCallControl control, CancellationToken cancellationToken) where TStreams : struct, IRpcClientStreamWriter
    {
        if (control.TypedInterceptors is { } chain && chain.HasCallInterceptors(in method))
            return EnumerateTypedOutputAsync(chain, method, request, requestCodec, responseCodec, streams, control, cancellationToken);
        var source = InvokeDuplexStreamingTransport(method, request, requestCodec, responseCodec,
            InterceptClientInput(streams, method, control, cancellationToken), control, cancellationToken);
        return InterceptClientOutput(source, method, control, cancellationToken);
    }

    private IAsyncEnumerable<T> InterceptClientOutput<T>(IAsyncEnumerable<T> source, RpcMethodDescriptor method,
        ResolvedCallControl control, CancellationToken cancellationToken)
        => control.TypedInterceptors is { HasResponseMessages: true } chain
            ? chain.InterceptResponseMessages(source, CreateTypedStreamingContext(method, control, cancellationToken))
            : source;

    private async IAsyncEnumerable<TResponse> EnumerateTypedOutputAsync<TRequest, TResponse, TStreams>(
        RpcGeneratedUnaryInterceptors chain, RpcMethodDescriptor method, TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, TStreams streams, ResolvedCallControl control,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        EnsureLogicalCallProgress(control);
        cancellationToken.ThrowIfCancellationRequested();

        var lifetime = control.OutputLifetime;
        lifetime?.RetainTypedExecution();
        CancellationTokenSource? deadlineCancellation = null;
        IAsyncEnumerator<TResponse>? enumerator = null;
        Task? outstanding = null;
        var handedOff = false;
        var replacement = false;
        var reading = false;
        var clock = _runtimeContext.TimeProvider;
        try
        {
            // Only deadline-bearing output needs an extra producer signal. In all other
            // cases the existing call/enumeration cancellation token is the producer signal.
            if (control.Deadline.HasValue)
                deadlineCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = deadlineCancellation?.Token ?? cancellationToken;
            var context = CreateTypedStreamingContext(method, control, token);
            // An Around stage can wrap the returned source or short-circuit before
            // reaching the transport. Capture each forwarded replacement at next.
            var output = chain.HasResponseMessages
                ? new OutputInterceptorState(context.DeadlineSink, context.Call.Metadata) : null;
            IAsyncEnumerable<TResponse> source;
            try
            {
                var terminal = new TypedOutputTerminal<TRequest, TResponse, TStreams>(
                    this, method, requestCodec, responseCodec, streams, control, token);
                var opening = InvokeTypedGeneratedAsync<TRequest, IAsyncEnumerable<TResponse>, TypedOutputTerminal<TRequest, TResponse, TStreams>>(
                    chain, request, requestCodec, output is null ? context : context with { DeadlineSink = output }, terminal);
                if (opening.IsCompleted || (!control.Deadline.HasValue && !token.CanBeCanceled))
                {
                    source = await opening.ConfigureAwait(false);
                }
                else
                {
                    var task = opening.AsTask();
                    outstanding = task;
                    source = await WaitForTypedOutputBoundaryAsync(task, control, clock, token).ConfigureAwait(false);
                    outstanding = null;
                }

                EnsureLogicalCallProgress(control);
                token.ThrowIfCancellationRequested();
                if (source is null)
                    throw new SharpLinkException(SharpLinkErrorCode.Internal, "An intercepted RPC output stream was null.");
                if (output is not null)
                    context = context.WithMetadata(output.Metadata);
            }
            finally
            {
                // A retained outer context must not keep a downstream replacement,
                // even when the opening fails or the caller leaves before next.
                output?.Close();
            }

            // The stock dispatcher already arbitrates deadlines and cancellation while it
            // waits for frames. Only a replacement source can need a separate wait.
            replacement = source is not TypedOutputTerminal<TRequest, TResponse, TStreams>.DeferredOutput;
            // The normal message iterator disposes its source inside MoveNext at EOF.
            // Keep replacement disposal here, including its synchronous prefix.
            var stages = replacement ? chain.ResponseMessageStages<TResponse>() : default;
            enumerator = (replacement ? source : chain.InterceptResponseMessages(source, context)).GetAsyncEnumerator(token);
            while (true)
            {
                reading = true;
                EnsureLogicalCallProgress(control);
                token.ThrowIfCancellationRequested();
                var pending = enumerator.MoveNextAsync();
                bool moved;
                if (!replacement || pending.IsCompleted || (!control.Deadline.HasValue && !token.CanBeCanceled))
                {
                    moved = await pending.ConfigureAwait(false);
                }
                else
                {
                    var task = pending.AsTask();
                    outstanding = task;
                    moved = await WaitForTypedOutputBoundaryAsync(task, control, clock, token).ConfigureAwait(false);
                    outstanding = null;
                }
                EnsureLogicalCallProgress(control);
                token.ThrowIfCancellationRequested();
                if (!moved)
                {
                    reading = false;
                    yield break;
                }
                var item = enumerator.Current;
                if (!stages.IsEmpty)
                {
                    context.EnsureProgress(recheckAuthentication: false);
                    for (var i = 0; i < stages.Length; i++)
                        item = stages.Span[i].Transform(item, context);
                    EnsureLogicalCallProgress(control);
                    token.ThrowIfCancellationRequested();
                }
                if (!method.ResponseNullable && default(TResponse) is null && item is null)
                    throw new SharpLinkException(SharpLinkErrorCode.Internal, "An intercepted RPC output item was null.");
                reading = false;
                yield return item;
            }
        }
        finally
        {
            var aborted = cancellationToken.IsCancellationRequested || control.Deadline.IsExpired(clock);
            try
            {
                if (aborted || outstanding is { IsCompleted: false })
                    CancelTypedOutput(deadlineCancellation);

                // MoveNext and Dispose may use the same async-iterator state. Never call
                // Dispose concurrently with a late MoveNext, even after a logical timeout.
                if (outstanding is not null && (aborted || !outstanding.IsCompleted))
                {
                    handedOff = true;
                    _ = DrainTypedOutputAsync(outstanding, enumerator, default, deadlineCancellation, lifetime);
                }
                else if (enumerator is not null && replacement &&
                    (control.Deadline.HasValue || cancellationToken.CanBeCanceled))
                {
                    // A live static stream can finish EOF synchronously. Isolate
                    // the entry to module code and any already-aborted cleanup.
                    // A pending receipt always waits under the original budget.
                    var disposal = DisposeReplacementAsync(enumerator, deferEntry: aborted || lifetime is not null);
                    try
                    {
                        if (!aborted)
                            await WaitForTypedOutputBoundaryAsync(disposal, control, clock, cancellationToken)
                                .ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!disposal.IsCompletedSuccessfully)
                        {
                            if (!disposal.IsCompleted)
                                CancelTypedOutput(deadlineCancellation);
                            handedOff = true;
                            _ = DrainTypedOutputAsync<TResponse>(disposal, null, default, deadlineCancellation, lifetime);
                        }
                    }
                }
                else if (enumerator is not null)
                {
                    var dispose = enumerator.DisposeAsync();
                    if (aborted && !dispose.IsCompleted)
                    {
                        handedOff = true;
                        _ = DrainTypedOutputAsync<TResponse>(null, null, dispose, deadlineCancellation, lifetime);
                    }
                    else
                        await dispose.ConfigureAwait(false);
                }
            }
            catch when (aborted || (replacement && reading))
            {
                // Preserve a selected read failure, cancellation or deadline.
            }
            finally
            {
                if (!handedOff)
                {
                    deadlineCancellation?.Dispose();
                    lifetime?.Dispose();
                }
            }
        }
    }

    private static async ValueTask<T> WaitForTypedOutputBoundaryAsync<T>(Task<T> operation, ResolvedCallControl control,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!control.Deadline.HasValue)
            return await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (await SharpLinkTimer.WaitAsync(operation, control.Deadline, clock, cancellationToken).ConfigureAwait(false))
            return await operation.ConfigureAwait(false);
        control.LogicalCall?.TryClaimDeadline();
        throw CreateDeadlineExceededException();
    }

    private static async Task<bool> DisposeReplacementAsync<T>(IAsyncEnumerator<T> enumerator, bool deferEntry)
    {
        if (deferEntry)
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await enumerator.DisposeAsync().ConfigureAwait(false);
        return false;
    }

    private static async Task DrainTypedOutputAsync<T>(Task? outstanding, IAsyncEnumerator<T>? enumerator,
        ValueTask dispose, CancellationTokenSource? cancellation, PreparedServerOutputLifetime? lifetime)
    {
        try
        {
            if (outstanding is not null)
            {
                try { await outstanding.ConfigureAwait(false); }
                catch { }
            }
            if (enumerator is not null)
            {
                // The abandoned move may already be complete at handoff.
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            else
                await dispose.ConfigureAwait(false);
        }
        catch { } // The caller has already received the logical terminal.
        finally
        {
            cancellation?.Dispose();
            lifetime?.Dispose();
        }
    }

    private static void CancelTypedOutput(CancellationTokenSource? cancellation)
    {
        try { cancellation?.Cancel(); }
        catch { } // User cancellation callbacks cannot replace the selected terminal.
    }

    private readonly struct TypedOutputTerminal<TRequest, TResponse, TStreams>(SharpLinkClient client, RpcMethodDescriptor method,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, TStreams streams, ResolvedCallControl control,
        CancellationToken cancellationToken) : IRpcGeneratedUnaryTerminal<TRequest, IAsyncEnumerable<TResponse>>
        where TStreams : struct, IRpcClientStreamWriter
    {
        // Acquiring next's output does not enumerate it. A response hook that
        // replaces the stream therefore does not orphan an already-started RPC.
        public ValueTask<IAsyncEnumerable<TResponse>> InvokeAsync(TRequest request, SharpLinkMetadata? metadata)
            => ValueTask.FromResult<IAsyncEnumerable<TResponse>>(new DeferredOutput(this, request, metadata));

        private IAsyncEnumerable<TResponse> Start(TRequest request, SharpLinkMetadata? metadata)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureLogicalCallProgress(control);
            var updated = control with { Metadata = metadata };
            return method.HasClientStreams
                ? client.InvokeDuplexStreamingTransport(method, request, requestCodec, responseCodec,
                    client.InterceptClientInput(streams, method, updated, cancellationToken), updated, cancellationToken)
                : client.InvokeServerStreamingTransport(method, request, requestCodec, responseCodec, updated, cancellationToken);
        }

        internal sealed class DeferredOutput(TypedOutputTerminal<TRequest, TResponse, TStreams> terminal, TRequest request, SharpLinkMetadata? metadata)
            : IAsyncEnumerable<TResponse>
        {
            private int _enumerated;

            public IAsyncEnumerator<TResponse> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.Exchange(ref _enumerated, 1) != 0)
                    throw new InvalidOperationException("The intercepted output can only be enumerated once.");
                return terminal.Start(request, metadata).GetAsyncEnumerator(cancellationToken);
            }
        }
    }
}
