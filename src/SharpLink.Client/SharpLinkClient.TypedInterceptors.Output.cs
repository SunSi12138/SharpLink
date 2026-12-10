using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private IAsyncEnumerable<TResponse> InvokeTypedOutput<TRequest, TResponse, TStreams>(
        ClientTypedRoute route, TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        TStreams streams, ResolvedCallControl control, CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
        => EnumerateTypedOutput(RequireTypedRoute<TRequest, IAsyncEnumerable<TResponse>>(route), request,
            new TypedOutputTerminal<TRequest, TResponse, TStreams>(requestCodec, responseCodec, streams),
            control, cancellationToken);

    private async IAsyncEnumerable<TResponse> EnumerateTypedOutput<TRequest, TResponse, TStreams>(
        ClientTypedRoute<TRequest, IAsyncEnumerable<TResponse>> route, TRequest request,
        TypedOutputTerminal<TRequest, TResponse, TStreams> terminal, ResolvedCallControl control,
        CancellationToken invocationCancellation, [EnumeratorCancellation] CancellationToken enumerationCancellation = default)
        where TStreams : struct, IRpcClientStreamWriter
    {
        // For a dynamic contract this is the existing module lifetime. A static typed call uses
        // the same output ownership handshake without acquiring a module lease.
        var lifetime = control.OutputLifetime ?? new NStudyServerOutputLifetime();
        try
        {
            invocationCancellation.ThrowIfCancellationRequested();
            enumerationCancellation.ThrowIfCancellationRequested();
            var selected = await InvokeClientTypedRoute(route, request, terminal,
                control with { PhysicalLifetime = lifetime }, invocationCancellation, poolChain: false).ConfigureAwait(false);
            EnsureLogicalCallProgress(control);
            if (selected is DeferredTypedOutput<TRequest, TResponse, TStreams> deferred &&
                ReferenceEquals(deferred.Lifetime, lifetime))
            {
                // The transport dispatcher owns its per-item wait, credit, deadline and cancellation.
                // This path does not add another wait to the ordinary protocol stream.
                await foreach (var item in deferred.WithCancellation(enumerationCancellation).ConfigureAwait(false))
                    yield return item;
            }
            else
            {
                // A middleware stream can be local, ignore cancellation or wrap the transport.
                // Keep the frozen deadline and validate its item nullability.
                await foreach (var item in EnumerateMiddlewareOutput(selected, route.Method.ResponseNullable, control,
                                   invocationCancellation, enumerationCancellation).ConfigureAwait(false))
                    yield return item;
            }
        }
        finally { lifetime.CloseConsumer(); }
    }

    private readonly struct TypedOutputTerminal<TRequest, TResponse, TStreams>(
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, TStreams streams)
        : IClientTypedTerminal<TRequest, IAsyncEnumerable<TResponse>> where TStreams : struct, IRpcClientStreamWriter
    {
        public ValueTask<IAsyncEnumerable<TResponse>> Invoke(SharpLinkClient client, RpcMethodDescriptor method,
            TRequest request, ResolvedCallControl control, CancellationToken cancellationToken)
            => ValueTask.FromResult<IAsyncEnumerable<TResponse>>(
                new DeferredTypedOutput<TRequest, TResponse, TStreams>(
                    client, method, request, requestCodec, responseCodec, streams, control, cancellationToken));
    }

    // A stream returned by next is a deferred entry, not an already-running dispatcher.
    // If a later stage selects a local replacement without enumerating this stream, no request
    // is emitted and no producer is started. Closed/replaced results cannot start a late RPC.
    private sealed class DeferredTypedOutput<TRequest, TResponse, TStreams>(
        SharpLinkClient client, RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec, TStreams streams, ResolvedCallControl control, CancellationToken invocationCancellation)
        : IAsyncEnumerable<TResponse> where TStreams : struct, IRpcClientStreamWriter
    {
        internal NStudyServerOutputLifetime Lifetime => control.OutputLifetime!;

        public IAsyncEnumerator<TResponse> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            invocationCancellation.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            EnsureLogicalCallProgress(control);
            var stream = method.Kind == RpcMethodKind.ServerStreaming
                ? client.InvokeServerStreamingCore(method, request, requestCodec, responseCodec, control, invocationCancellation)
                : client.InvokeDuplexStreamingCore(method, request, requestCodec, responseCodec, streams, control, invocationCancellation);
            return stream.GetAsyncEnumerator(cancellationToken);
        }
    }

    private async IAsyncEnumerable<T> EnumerateMiddlewareOutput<T>(IAsyncEnumerable<T> selected, bool responseNullable,
        ResolvedCallControl control, CancellationToken invocationCancellation,
        [EnumeratorCancellation] CancellationToken enumerationCancellation)
    {
        var lifetimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(invocationCancellation, enumerationCancellation);
        IAsyncEnumerator<T>? enumerator = null;
        Task<bool>? pendingMove = null;
        var clock = _runtimeContext.TimeProvider;
        try
        {
            enumerator = selected.GetAsyncEnumerator(lifetimeCancellation.Token);
            while (true)
            {
                EnsureLogicalCallProgress(control);
                var move = enumerator.MoveNextAsync();
                bool hasNext;
                if (!control.Deadline.HasValue)
                {
                    hasNext = await move.ConfigureAwait(false);
                }
                else if (move.IsCompletedSuccessfully)
                {
                    hasNext = move.Result;
                    EnsureLogicalCallProgress(control);
                }
                else
                {
                    pendingMove = move.AsTask();
                    if (!await SharpLinkTimer.WaitAsync(pendingMove, control.Deadline, clock, lifetimeCancellation.Token).ConfigureAwait(false))
                    {
                        control.LogicalCall?.TryClaimDeadline();
                        throw CreateDeadlineExceededException();
                    }
                    var receipt = pendingMove;
                    pendingMove = null;
                    hasNext = await receipt.ConfigureAwait(false);
                }

                if (!hasNext)
                    yield break;
                var item = enumerator.Current;
                if (!responseNullable && item is null)
                    throw new InvalidCastException("A non-nullable intercepted RPC stream response was null.");
                yield return item;
            }
        }
        finally
        {
            try { lifetimeCancellation.Cancel(); }
            catch { /* Preserve the terminal result if an application cancellation callback faults. */ }

            if (pendingMove is not null)
            {
                // A timeout/cancellation can win while a user iterator is still in MoveNext.
                // Its Dispose must not run concurrently with that MoveNext.
                var owner = control.OutputLifetime?.RetainModuleForIteratorDrain();
                _ = DrainMiddlewareOutputAsync(pendingMove, enumerator!, lifetimeCancellation, owner);
            }
            else
            {
                try
                {
                    if (enumerator is not null)
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                }
                finally { lifetimeCancellation.Dispose(); }
            }
        }
    }

    private static async Task DrainMiddlewareOutputAsync<T>(
        Task<bool> move, IAsyncEnumerator<T> enumerator, CancellationTokenSource lifetimeCancellation,
        NStudyServerOutputLifetime? owner)
    {
        try { _ = await move.ConfigureAwait(false); }
        catch { }

        try { await enumerator.DisposeAsync().ConfigureAwait(false); }
        catch { }
        finally
        {
            try { lifetimeCancellation.Dispose(); }
            finally { owner?.Dispose(); }
        }
    }
}
