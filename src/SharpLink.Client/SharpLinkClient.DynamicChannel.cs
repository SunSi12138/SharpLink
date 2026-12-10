using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal static class SharpLinkModuleRpcChannel
{
    internal static ValueTask<TResponse> InvokeUnaryWithModule<TRequest, TResponse>(SharpLinkClient inner,
        SharpLinkDynamicModule module, RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken, SharpLinkClient.NStudyPreparedSite prepared,
        in SharpLinkCallContextValue parent, RpcMetricIdentity? metricIdentity, SharpLinkClient.ClientProxyRegistration registration)
    {
        if (!module.TryAcquire(false, out var lease))
            return ValueTask.FromException<TResponse>(Draining());
        var resources = CaptureResources(inner, module, lease, method, registration, cancellationToken, null, out var generation);
        ValueTask<TResponse> call;
        try
        {
            call = inner.InvokeUnary(method, request, requestCodec, responseCodec, metadata, resources.Token,
                prepared, in parent, metricIdentity, registration, generation, resources.PhysicalLifetime);
            if (!call.IsCompletedSuccessfully)
            {
                // A collectible result must not close a pooling builder cache.
                return typeof(TResponse).IsCollectible
                    ? AwaitAsync(call, resources)
                    : AwaitPooledUnaryAsync(call, resources);
            }
        }
        catch { resources.Dispose(); throw; }
        resources.Dispose();
        return call;
    }

    internal static ValueTask InvokeOneWayWithModule<TRequest, TStreams>(SharpLinkClient inner,
        SharpLinkDynamicModule module, RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, in TStreams streams, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken, SharpLinkClient.NStudyPreparedSite prepared, RpcMetricIdentity? metricIdentity = null,
        SharpLinkClient.ClientProxyRegistration? registration = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        if (!module.TryAcquire(method.HasClientStreams, out var lease))
            return ValueTask.FromException(Draining());
        var resources = CaptureResources(inner, module, lease, method, registration, cancellationToken, null, out var generation);
        ValueTask call;
        try
        {
            call = inner.InvokeOneWay(method, request, requestCodec, streams, metadata, resources.Token, prepared,
                metricIdentity, registration, generation, resources.PhysicalLifetime);
            if (!call.IsCompletedSuccessfully)
                return AwaitAsync(call, resources);
        }
        catch { resources.Dispose(); throw; }
        resources.Dispose();
        return call;
    }

    internal static ValueTask<TResponse> InvokeClientStreamingWithModule<TRequest, TResponse, TStreams>(
        SharpLinkClient inner, SharpLinkDynamicModule module, RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkClient.NStudyPreparedSite prepared, RpcMetricIdentity? metricIdentity = null,
        SharpLinkClient.ClientProxyRegistration? registration = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        if (!module.TryAcquire(true, out var lease))
            return ValueTask.FromException<TResponse>(Draining());
        if (!module.TryAcquire(true, out var producerLease))
        {
            lease.Dispose();
            return ValueTask.FromException<TResponse>(Draining());
        }
        var producerLifetime = new SharpLinkClientStreamModuleLeaseOwner(producerLease);
        var resources = CaptureResources(inner, module, lease, method, registration,
            cancellationToken, producerLifetime, out var generation);
        ValueTask<TResponse> call;
        try
        {
            call = inner.InvokeClientStreaming(method, request, requestCodec, responseCodec, streams,
                metadata, resources.Token, prepared, producerLifetime, metricIdentity, registration,
                generation, resources.PhysicalLifetime);
            if (!call.IsCompletedSuccessfully)
                return AwaitAsync(call, resources);
        }
        catch { resources.Dispose(); throw; }
        resources.Dispose();
        return call;
    }

    internal static IAsyncEnumerable<TResponse> InvokeServerStreamingDeferred<TRequest, TResponse>(
        SharpLinkClient inner, SharpLinkDynamicModule? module, RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkClient.NStudyPreparedSite prepared, RpcMetricIdentity? metricIdentity = null,
        SharpLinkClient.ClientProxyRegistration? registration = null)
    {
        var interceptors = inner.CaptureInterceptorGenerationForInvocation();
        var typed = interceptors.FindTypedRoute(registration, method);
        var control = inner.ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: false, interceptors, metricIdentity: metricIdentity) with
        { PreparedSite = prepared };
        return module is null
            ? new StaticServerStreamingInvocation<TRequest, TResponse>(inner, method, request, requestCodec,
                responseCodec, interceptors, control, cancellationToken, metricIdentity, typed)
            : EnumerateModuleServerStream(inner, module, method, request, requestCodec, responseCodec,
                interceptors, control, cancellationToken, metricIdentity, typed);
    }

    internal static IAsyncEnumerable<TResponse> InvokeDuplexStreamingDeferred<TRequest, TResponse, TStreams>(
        SharpLinkClient inner, SharpLinkDynamicModule? module, RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkClient.NStudyPreparedSite prepared, RpcMetricIdentity? metricIdentity = null,
        SharpLinkClient.ClientProxyRegistration? registration = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var interceptors = inner.CaptureInterceptorGenerationForInvocation();
        var typed = interceptors.FindTypedRoute(registration, method);
        var control = inner.ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: false, interceptors, metricIdentity: metricIdentity) with
        { PreparedSite = prepared };
        var invocation = new DuplexInvocation<TRequest, TResponse, TStreams>(inner, module,
            method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken, metricIdentity, typed);
        return module is null ? invocation : invocation.EnumerateAsync();
    }

    private static InvocationResources CaptureResources(SharpLinkClient client, SharpLinkDynamicModule module,
        SharpLinkDynamicModuleLease lease, RpcMethodDescriptor method, SharpLinkClient.ClientProxyRegistration? registration,
        CancellationToken cancellationToken, SharpLinkClientStreamModuleLeaseOwner? input,
        out SharpLinkClient.ClientInterceptorGeneration generation)
    {
        CombinedCancellation combined = default;
        try
        {
            combined = Combine(cancellationToken, module.ForcedCancellation);
            // Use the same snapshot both to decide whether physical callbacks
            // exist and to invoke them. Bare dynamic calls need no new owner.
            generation = client.CaptureInterceptorGenerationForInvocation();
            if (generation.Count == 0 && generation.FindTypedRoute(registration, method) is null)
                return new(combined.Token, null, lease, combined.Source, input);
            return new(combined.Token, new ClientRpcModuleLifetime(lease, combined.Source, input));
        }
        catch
        {
            ClientRpcModuleResources.Release(lease, combined.Source, input);
            throw;
        }
    }

    private static async ValueTask<T> AwaitAsync<T>(ValueTask<T> call, InvocationResources resources)
    {
        try { return await call.ConfigureAwait(false); }
        finally { resources.Dispose(); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<T> AwaitPooledUnaryAsync<T>(ValueTask<T> call, InvocationResources resources)
    {
        try { return await call.ConfigureAwait(false); }
        finally
        {
            call = default;
            var owned = resources;
            resources = default;
            owned.Dispose();
        }
    }

    private static async ValueTask AwaitAsync(ValueTask call, InvocationResources resources)
    {
        try { await call.ConfigureAwait(false); }
        finally { resources.Dispose(); }
    }

    private readonly record struct InvocationResources(CancellationToken Token, ClientRpcPhysicalLifetime? PhysicalLifetime,
        SharpLinkDynamicModuleLease Lease = default, CancellationTokenSource? Linked = null,
        SharpLinkClientStreamModuleLeaseOwner? Input = null)
    {
        internal void Dispose()
        {
            if (PhysicalLifetime is { } lifetime)
                lifetime.Dispose();
            else
                ClientRpcModuleResources.Release(Lease, Linked, Input);
        }
    }

    private static void ClaimStaticOutputEnumeration(ref int enumerated)
    {
        if (Interlocked.Exchange(ref enumerated, 1) != 0)
            throw new InvalidOperationException("A logical RPC stream can only be enumerated once.");
    }

    private sealed class StaticServerStreamingInvocation<TRequest, TResponse>(
        SharpLinkClient inner, RpcMethodDescriptor method, TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkClient.ClientInterceptorGeneration interceptors,
        SharpLinkClient.ResolvedCallControl control,
        CancellationToken callCancellation, RpcMetricIdentity? metricIdentity, SharpLinkClient.ClientTypedRoute? typed) : IAsyncEnumerable<TResponse>
    {
        private int _enumerated;

        public IAsyncEnumerator<TResponse> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            ClaimStaticOutputEnumeration(ref _enumerated);
            return EnumerateAsync(cancellationToken);
        }

        private async IAsyncEnumerator<TResponse> EnumerateAsync(CancellationToken enumerationCancellation)
        {
            SharpLinkClient.EnsureLogicalCallProgress(control);
            var stream = inner.InvokeServerStreamingResolved(method, request, requestCodec, responseCodec,
                interceptors, control, callCancellation, metricIdentity, typed);
            await foreach (var item in stream.WithCancellation(enumerationCancellation).ConfigureAwait(false))
                yield return item;
        }
    }

    private static async IAsyncEnumerable<TResponse> EnumerateModuleServerStream<TRequest, TResponse>(
        SharpLinkClient inner, SharpLinkDynamicModule module, RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        SharpLinkClient.ClientInterceptorGeneration interceptors,
        SharpLinkClient.ResolvedCallControl control,
        CancellationToken callCancellation,
        RpcMetricIdentity? metricIdentity,
        SharpLinkClient.ClientTypedRoute? typed,
        [EnumeratorCancellation] CancellationToken enumerationCancellation = default)
    {
        SharpLinkClient.EnsureLogicalCallProgress(control);
        if (!module.TryAcquire(true, out var lease))
        {
            SharpLinkClient.EnsureLogicalCallProgress(control);
            throw Draining();
        }
        var (token, lifetime) = CreateOutputLifetime(module, lease, callCancellation);
        try
        {
            SharpLinkClient.EnsureLogicalCallProgress(control);
            var stream = inner.InvokeServerStreamingResolved(
                method, request, requestCodec, responseCodec, interceptors,
                control with { PhysicalLifetime = lifetime }, token, metricIdentity, typed);
            await foreach (var item in stream.WithCancellation(enumerationCancellation).ConfigureAwait(false))
                yield return item;
        }
        finally { lifetime.CloseConsumer(); }
    }

    // Capture call-time arguments once instead of copying them into the
    // iterator's initial and per-enumeration fields.
    private sealed class DuplexInvocation<TRequest, TResponse, TStreams>(
        SharpLinkClient inner,
        SharpLinkDynamicModule? module,
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        TStreams streams,
        SharpLinkClient.ClientInterceptorGeneration interceptors,
        SharpLinkClient.ResolvedCallControl control,
        CancellationToken callCancellation, RpcMetricIdentity? metricIdentity, SharpLinkClient.ClientTypedRoute? typed) : IAsyncEnumerable<TResponse>
        where TStreams : struct, IRpcClientStreamWriter
    {
        private int _enumerated;

        public IAsyncEnumerator<TResponse> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            ClaimStaticOutputEnumeration(ref _enumerated);
            return EnumerateAsync().GetAsyncEnumerator(cancellationToken);
        }

        internal async IAsyncEnumerable<TResponse> EnumerateAsync(
            [EnumeratorCancellation] CancellationToken enumerationCancellation = default)
        {
            SharpLinkClient.EnsureLogicalCallProgress(control);
            SharpLinkDynamicModuleLease lease = default;
            if (module is not null && !module.TryAcquire(true, out lease))
            {
                SharpLinkClient.EnsureLogicalCallProgress(control);
                throw Draining();
            }

            SharpLinkDynamicModuleLease producerLease = default;
            if (module is not null)
            {
                try
                {
                    SharpLinkClient.EnsureLogicalCallProgress(control);
                    if (!module.TryAcquire(true, out producerLease))
                    {
                        SharpLinkClient.EnsureLogicalCallProgress(control);
                        throw Draining();
                    }
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }

            var producerLifetime = module is null ? null : new SharpLinkClientStreamModuleLeaseOwner(producerLease);
            var (token, outputLifetime) = module is null
                ? (callCancellation, (NStudyServerOutputLifetime?)null)
                : CreateOutputLifetime(module, lease, callCancellation, producerLifetime);
            try
            {
                // Static calls have no module owner acquisition between the entry
                // check and BeginDuplexStreamingResolved's own progress check.
                if (module is not null)
                    SharpLinkClient.EnsureLogicalCallProgress(control);
                var stream = inner.BeginDuplexStreamingResolved(
                    method, request, requestCodec, responseCodec, streams, interceptors,
                    module is null ? control : control with { InputLifetime = producerLifetime, PhysicalLifetime = outputLifetime },
                    token, metricIdentity, typed);
                var ownsLogicalCall = true;
                IAsyncEnumerator<TResponse>? enumerator = null;
                try
                {
                    enumerator = stream.GetAsyncEnumerator(enumerationCancellation);
                    while (true)
                    {
                        bool hasNext;
                        try { hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false); }
                        catch { ReleaseLogicalCall(ref ownsLogicalCall); throw; }
                        if (!hasNext)
                        {
                            // Logical completion precedes any physical wait in DisposeAsync.
                            ReleaseLogicalCall(ref ownsLogicalCall);
                            break;
                        }
                        yield return enumerator.Current;
                    }
                }
                finally
                {
                    try
                    {
                        if (enumerator is not null)
                            await enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                    finally { ReleaseLogicalCall(ref ownsLogicalCall); }
                }
            }
            finally
            {
                outputLifetime?.CloseConsumer();
            }
        }

        private void ReleaseLogicalCall(ref bool owned)
        {
            if (!owned)
                return;
            owned = false;
            inner.ReleaseDirectLogicalInvocation();
        }
    }

    private static (CancellationToken Token, NStudyServerOutputLifetime Lifetime) CreateOutputLifetime(
        SharpLinkDynamicModule module, SharpLinkDynamicModuleLease lease, CancellationToken cancellationToken,
        SharpLinkClientStreamModuleLeaseOwner? input = null)
    {
        CombinedCancellation combined = default;
        try
        {
            combined = Combine(cancellationToken, module.ForcedCancellation);
            return (combined.Token, new NStudyModuleOutputLifetime(lease, combined.Source, input));
        }
        catch
        {
            ClientRpcModuleResources.Release(lease, combined.Source, input);
            throw;
        }
    }

    internal static SharpLinkException Draining() => new(SharpLinkErrorCode.Unavailable, "RPC module is draining");

    private static CombinedCancellation Combine(CancellationToken caller, CancellationToken moduleToken)
    {
        if (!caller.CanBeCanceled)
            return new CombinedCancellation(moduleToken, null);
        var source = CancellationTokenSource.CreateLinkedTokenSource(caller, moduleToken);
        return new CombinedCancellation(source.Token, source);
    }

    private readonly struct CombinedCancellation(CancellationToken token, CancellationTokenSource? source)
    {
        internal CancellationToken Token { get; } = token;
        internal CancellationTokenSource? Source => source;
    }
}

internal sealed class SharpLinkClientStreamModuleLeaseOwner(SharpLinkDynamicModuleLease lease) : IDisposable
{
    private int _claimed;

    internal SharpLinkDynamicModuleLease TakeLease()
    {
        if (Interlocked.CompareExchange(ref _claimed, 1, 0) != 0)
            throw new InvalidOperationException("The dynamic client-stream producer lease was already claimed.");
        return lease;
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _claimed, 2, 0) == 0)
            lease.Dispose();
    }
}
