using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

/// <summary>
/// Locks the allocation boundary of <see cref="SharpLinkClient.ClientLogicalCallState"/>: only call
/// shapes with more than one participant may observe the shared deadline claim, because only those
/// participants need the object at all. The decision must also come from the interceptor generation
/// captured by the same entry point that later executes the pipeline.
/// </summary>
public sealed class SharpLinkClientLogicalCallAllocationTests
{
    [Test]
    public async Task OnlyMultiParticipantCallShapesShouldAllocateASharedLogicalCall()
    {
        var timeProvider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport, builder => builder.UseTimeProvider(timeProvider));
        var interceptors = CaptureInterceptorGeneration(client);

        var unary = Resolve(client, RpcMethodKind.Unary, hasClientStreams: false, interceptors);
        Ensure(unary.LogicalCall is null,
            "a plain timed Unary is single-participant and must not allocate a shared logical call");
        Ensure(unary.RetryGeneration is not null,
            "an idempotent Unary must still carry its captured retry generation on the control");

        var oneWay = Resolve(client, RpcMethodKind.OneWay, hasClientStreams: false, interceptors);
        Ensure(oneWay.LogicalCall is null,
            "a plain timed OneWay is single-participant and must not allocate a shared logical call");

        var streamedOneWay = Resolve(client, RpcMethodKind.OneWay, hasClientStreams: true, interceptors);
        Ensure(streamedOneWay.LogicalCall is not null,
            "a OneWay client-stream producer shares its deadline claim with the invoker");

        foreach (var kind in new[]
                 {
                     RpcMethodKind.ClientStreaming,
                     RpcMethodKind.ServerStreaming,
                     RpcMethodKind.DuplexStreaming
                 })
        {
            var control = Resolve(
                client, kind, hasClientStreams: kind is not RpcMethodKind.ServerStreaming, interceptors);
            Ensure(control.LogicalCall is not null,
                $"{kind} has more than one participant and must share one logical call");
        }
    }

    [Test]
    public async Task SharedLogicalCallAllocationShouldFollowTheCapturedInterceptorGeneration()
    {
        var timeProvider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport, builder => builder.UseTimeProvider(timeProvider));
        await client.ConnectAsync();

        // Capture the generation the way an entry point does, then publish an interceptor. The
        // allocation decision belongs to the captured generation: a live re-read here could select
        // an intercepted pipeline while the control carries no shared deadline state.
        var capturedBeforeReplacement = CaptureInterceptorGeneration(client);
        Ensure(capturedBeforeReplacement.Snapshot is null, "the client starts without interceptors");
        client.TryReplaceInterceptors([new NoOpInterceptor()]).RequirePublished();

        var staleControl = Resolve(
            client, RpcMethodKind.Unary, hasClientStreams: false, capturedBeforeReplacement);
        Ensure(staleControl.LogicalCall is null,
            "an interceptor published after the capture belongs to the next logical call");

        var live = CaptureInterceptorGeneration(client);
        Ensure(live.Snapshot is not null && ((SharpLinkClient)client).TypedInterceptors.GetSnapshot().Count == 1, "the replaced generation publishes one interceptor");
        var interceptedControl = Resolve(client, RpcMethodKind.Unary, hasClientStreams: false, live);
        Ensure(interceptedControl.LogicalCall is not null,
            "a captured interceptor pipeline must share the logical deadline state");
        Ensure(interceptedControl.RetryGeneration is not null,
            "the captured retry generation must survive the interceptor path");

        await VerifyTimedResponseRetrySelectionAsync();
    }

    private static async Task VerifyTimedResponseRetrySelectionAsync()
    {
        var response = SharpLinkInterceptorRegistration.Response<int>(static (value, _) => value);
        void Configure(SharpLinkClientBuilder builder)
        {
            builder.UseRetry(options => options.MaxAttempts = 2);
            builder.AddInterceptor(response);
        }

        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory(), Configure);
        var captured = CaptureInterceptorGeneration(client);
        var around = SharpLinkInterceptorRegistration.AroundResponse<int>(new NoOpInterceptor());
        client.TypedInterceptors.Replace([around]);

        var control = Resolve(client, RpcMethodKind.Unary, false, captured);
        Ensure(control.Deadline.HasValue && control.RetryGeneration is { Enabled: true } &&
            control.TypedInterceptors is not null && control.LogicalCall is null,
            "a captured response-only retry must check its system deadline without a shared object");
        Ensure(Resolve(client, RpcMethodKind.Unary, false, CaptureInterceptorGeneration(client)).LogicalCall is not null,
            "an around interceptor filtered by response type can detach its terminal");
        client.TypedInterceptors.Add(response);
        Ensure(Resolve(client, RpcMethodKind.Unary, false, CaptureInterceptorGeneration(client)).LogicalCall is not null,
            "a response transform must not hide an around interceptor in the same chain");

        await using var custom = ClientBuilderTestHelper.Build(new TestClientTransportFactory(), builder =>
        {
            Configure(builder);
            builder.UseTimeProvider(new ManualTimeProvider());
        });
        Ensure(Resolve(custom, RpcMethodKind.Unary, false, CaptureInterceptorGeneration(custom)).LogicalCall is not null,
            "a custom clock still requires a shared deadline claim for a response transform");

        await using var admitted = ClientBuilderTestHelper.BuildEndpoint(
            SharpLinkClientRetrySharedSupport.Endpoint("response-only", 5001), new TestClientTransportFactory(), builder =>
            {
                Configure(builder);
                builder.UseEndpointAdmission(new SharpLinkClientRetryDeadlineSupport.CountingAdmissionPolicy());
            });
        Ensure(Resolve(admitted, RpcMethodKind.Unary, false, CaptureInterceptorGeneration(admitted)).LogicalCall is not null,
            "endpoint admission still requires a shared deadline claim for a response transform");
    }

    private static SharpLinkClient.ResolvedCallControl Resolve(
        SharpLinkClient client,
        RpcMethodKind kind,
        bool hasClientStreams,
        SharpLinkClient.TypedInterceptorSelection interceptors)
    {
        var method = new RpcMethodDescriptor(
            ContractId: 1,
            MethodId: 2801,
            Kind: kind,
            HasResponsePayload: kind is not RpcMethodKind.OneWay,
            HasClientStreams: hasClientStreams,
            HasMethodTimeout: true,
            MethodTimeout: TimeSpan.FromSeconds(5),
            IsIdempotent: kind is RpcMethodKind.Unary);
        return client.ResolveCallControlForInvocation(
            method, metadata: null, includeClientDefault: false, typedSelection: interceptors);
    }

    private static SharpLinkClient.TypedInterceptorSelection CaptureInterceptorGeneration(
        SharpLinkClient client)
        => new(client.TypedInterceptors.Capture());

    private sealed class NoOpInterceptor : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => next.InvokeAsync(request);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
