using SharpLink.Sdk;

namespace SharpLink.UnitTests;

public sealed class UnifiedInterceptorTests
{
    private static readonly RpcMethodDescriptor Method =
        new(1, 2, RpcMethodKind.Unary, true, false, false, null);

    [Test]
    public async Task MetadataChangesOnlyForDescendantsAndNextCanEnterOnce()
    {
        var original = new SharpLinkMetadata(new KeyValuePair<string, string>("tenant", "before"));
        var replacement = new SharpLinkMetadata(new KeyValuePair<string, string>("tenant", "after"));
        var probe = new Probe();
        var chain = new RpcGeneratedUnaryInterceptors(
            [new(new ReplaceMetadata(replacement)), new(probe)], detachedResults: true);
        var context = new SharpLinkUnaryCallContext(Method,
            new SharpLinkCallContextValue(null, null, original, default, TimeProvider.System), default);

        var response = await chain.InvokeAsync<int, int, Terminal>(11, context, new(probe));
        Check(response == 11 && probe.Calls == 1, "only the first continuation may reach the terminal");
        Check(ReferenceEquals(original, context.Call.Metadata) && ReferenceEquals(replacement, probe.Seen),
            "a replacement applies only to the remaining outbound stages");
        Check(probe.Observation is { Status: SharpLinkInvocationStatus.Succeeded, Exception: null },
            "the retained observation must survive physical completion");
        var first = probe.Observation;

        var cleared = new RpcGeneratedUnaryInterceptors(
            [new(new ReplaceMetadata(null)), new(probe)], detachedResults: true);
        Check(await cleared.InvokeAsync<int, int, Terminal>(17, context, new(probe)) == 17 &&
            probe.Seen is null && !ReferenceEquals(first, probe.Observation),
            "clearing metadata on a reused lease must not inherit the former observation");
    }

    [Test]
    public async Task AReceiverCannotChangeCallerMetadata()
    {
        var probe = new Probe();
        var chain = new RpcGeneratedUnaryInterceptors([new(new ReplaceMetadata(null)), new(probe)]);
        var context = new SharpLinkUnaryCallContext(Method,
            new SharpLinkCallContextValue("peer", null, null, default, TimeProvider.System), default);
        try
        {
            await chain.InvokeAsync<int, int, Terminal>(11, context, new(probe));
        }
        catch (InvalidOperationException error) when (error.Message.Contains("outbound", StringComparison.Ordinal))
        {
            Check(probe.Calls == 0, "an invalid continuation must not invoke user code");
            return;
        }
        throw new InvalidOperationException("an inbound replacement was accepted");
    }

    private sealed class ReplaceMetadata(SharpLinkMetadata? metadata) : ISharpLinkInterceptor
    {
        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var observation = next.Observe();
            await Task.Yield();
            var response = await next.InvokeAsync(request, metadata);
            Check(observation.Status == SharpLinkInvocationStatus.Succeeded, "the physical child completed");
            try { _ = next.InvokeAsync(request); }
            catch (InvalidOperationException) { return response; }
            throw new InvalidOperationException("a completed continuation accepted a second child");
        }
    }

    private sealed class Probe : ISharpLinkInterceptor
    {
        internal SharpLinkInvocationObservation? Observation;
        internal SharpLinkMetadata? Seen;
        internal int Calls;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Observation = next.Observe();
            Seen = context.Call.Metadata;
            return next.InvokeAsync(request);
        }
    }

    private readonly struct Terminal(Probe probe) : IRpcGeneratedUnaryTerminal<int, int>
    {
        public ValueTask<int> InvokeAsync(int request, SharpLinkMetadata? metadata)
        {
            probe.Calls++;
            Check(probe.Seen?.Count == metadata?.Count && probe.Seen?[0].Value == metadata?[0].Value,
                "the terminal receives the effective metadata");
            return ValueTask.FromResult(request);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
