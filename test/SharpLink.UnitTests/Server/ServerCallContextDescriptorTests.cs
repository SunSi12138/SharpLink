using System.Buffers;
using System.IO.Pipelines;
using System.Threading;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    public async Task StubCannotPublishAMatchingMethodIdWithDifferentInvocationFacts()
    {
        var declared = new RpcMethodDescriptor(81, 17, RpcMethodKind.Unary, true, false, false, null);
        foreach (var actual in new[] { declared with { ContractId = 82 }, declared with { SupportsCancellation = true } })
        {
            var stub = new CallContextCountingStub(actual, found: true);
            await using var registration = ServiceRegistration.CreateSingleton(
                typeof(object), stub, new object(), ownsService: false);
            var rejected = false;
            try { PreparedServerDispatchFixture.PrepareRegistration(registration, declared); }
            catch (InvalidOperationException) { rejected = true; }
            Ensure(rejected && stub.LookupCount == 1 && !registration.TryGetPreparedMethod(declared.MethodId, out _),
                "a stub must return the declared contract and all invocation facts before publication");
        }
    }

    [Test]
    public async Task SessionRetirementUsesOwnedRoutesAndPreservesEachRegistrationsMethodSlot()
    {
        var method = new RpcMethodDescriptor(81, 17, RpcMethodKind.Unary, true, false, false, null);
        var stub = new CallContextCountingStub(method, found: true);
        await using var registration = ServiceRegistration.CreateSingleton(
            typeof(object), stub, new object(), ownsService: false);
        PreparedServerDispatchFixture.PrepareRegistration(registration, method);
        var first = new ServerPreparedBindings();
        var second = new ServerPreparedBindings();
        Ensure(first.TryInstall(registration, out var one, out var receipt), "issue the first receipt");
        Ensure(second.TryInstall(registration, out var two, out var peer), "issue the second receipt");
        var original = receipt[0].RouteId;
        receipt[0] = default; // The encoder is done. The table must have independent retirement state.
        var borrowed = first.BorrowDispatch(original, out var use);
        using (use)
        {
            Ensure(borrowed.HasMethod && borrowed.Facts.Descriptor == method, "recover the exact dispatch facts");
            first.Release(one);
            Ensure(!use.CanPrepareDispatch() && first.IsRetired(original), "the original route retired");
            Ensure(first.TryInstall(registration, out var replacement, out var next), "issue the replacement");
            Ensure(next[0].RouteId.Generation > original.Generation && !first.BorrowDispatch(original, out _).IsBound,
                "an old route cannot admit the replacement");
            first.Release(replacement);
        }
        var remaining = second.BorrowDispatch(peer[0].RouteId, out var peerUse);
        using (peerUse)
        {
            Ensure(remaining.HasMethod && remaining.Facts.Descriptor == method && peerUse.CanPrepareDispatch(),
                "one session retiring does not close its sibling");
            second.Release(two);
        }
        Ensure(stub.LookupCount == 1 && first.Snapshot() == (0, 0, 0) && second.Snapshot() == (0, 0, 0),
            "session installs share one preparation and release all grants");
    }

    [Test]
    public async Task InterceptedCallContextShouldResolveDescriptorExactlyOnce()
    {
        var interceptor = new CallContextTestInterceptor();
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseTransport(new IdleListener())
            .AddInterceptor(interceptor)
            .Build();
        var input = new Pipe();
        var output = new Pipe();
        var endpoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 1212);
        var reads = 0;
        var transport = RpcSessionTestFixture.Transport("descriptor-with-interceptor", input.Reader, output.Writer);
        await using var session = new RpcSession(new EndpointProbeTransport(transport, () =>
        {
            reads++;
            return endpoint;
        }), RpcSessionTestFixture.ServerOptions());
        RpcSessionTestFixture.CompleteHandshake(session);
        var connection = CreateConnection(session);
        Ensure(connection.MarkReady(null), "connection ready");

        try
        {
            var descriptor = new RpcMethodDescriptor(
                ContractId: 81,
                MethodId: 17,
                Kind: RpcMethodKind.Unary,
                HasResponsePayload: true,
                HasClientStreams: false,
                HasMethodTimeout: true,
                MethodTimeout: TimeSpan.FromSeconds(3),
                IsIdempotent: true,
                ResponseNullable: true);
            var stub = new CallContextCountingStub(descriptor, found: true);
            await using var registration = ServiceRegistration.CreateSingleton(
                typeof(object), stub, new object(), ownsService: false);
            var prepared = PrepareContextDescriptor(registration, descriptor);
            reads = 0;
            var snapshot = server.CreateCallContext(connection, prepared, 42, default, null, out var interceptors)!;
            Ensure(reads == 1, "dispatch setup must capture the transport endpoint before service execution");
            var bridge = new ServerGeneratedBridge(server, session, connection.CallCancellations);
            var entry = new RpcGeneratedEntryDeadline(snapshot, interceptors);
            server.TypedInterceptors.Clear();
            var reply = await bridge.InvokeUnary<int, int, DescriptorTerminal>(in prepared, 42, 17, default, in entry, default);
            var context = interceptor.Context;

            Ensure(stub.LookupCount == 1,
                "interceptor context must reuse the descriptor resolved once at publication");
            Ensure(context.Method == descriptor,
                "interceptor context must expose the exact previously resolved descriptor");
            Ensure(context.RequestId == 42 && context.Call.SessionId == session.Id,
                "interceptor context must preserve request and connection identity");
            Ensure(reads == 1 && ReferenceEquals(context.RemoteEndPoint, endpoint),
                "generated execution must reuse the captured transport endpoint");
            Ensure(entry.HasTypedInterceptors && reply == 17 && interceptor.Hits == 1,
                "interceptor context must retain its captured generation");

            // A custom stub that lacks the declared method cannot publish a binding;
            // creating a conservative Unary fact here would restore the old fallback.
            var missing = new CallContextCountingStub(descriptor, found: false);
            await using var incomplete = ServiceRegistration.CreateSingleton(
                typeof(object), missing, new object(), ownsService: false);
            var rejected = false;
            try { PreparedServerDispatchFixture.PrepareRegistration(incomplete, descriptor); }
            catch (InvalidOperationException) { rejected = true; }
            Ensure(rejected && missing.LookupCount == 1 && !incomplete.TryGetPreparedMethod(descriptor.MethodId, out _),
                "an absent descriptor must stop publication without leaving a fallback method");
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    [Test]
    public async Task UninterceptedCallContextShouldKeepZeroDescriptorLookups()
    {
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseTransport(new IdleListener())
            .Build();
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "descriptor-without-interceptor",
            input.Reader,
            output.Writer,
            RpcSessionTestFixture.ServerOptions());
        var connection = CreateConnection(session);
        Ensure(connection.MarkReady(null), "connection ready");

        try
        {
            var descriptor = new RpcMethodDescriptor(
                81, 17, RpcMethodKind.Unary,
                HasResponsePayload: true,
                HasClientStreams: false,
                HasMethodTimeout: false,
                MethodTimeout: null);
            var stub = new CallContextCountingStub(descriptor, found: true);
            await using var registration = ServiceRegistration.CreateSingleton(
                typeof(object), stub, new object(), ownsService: false);
            var prepared = PrepareContextDescriptor(registration, descriptor);
            var context = server.CreateCallContext(connection, prepared, 44, default, null, out _);

            Ensure(stub.LookupCount == 1,
                "no-interceptor fast path must not perform another lookup after publication");
            Ensure(ReferenceEquals(context, connection.DefaultCallContext),
                "no-interceptor fast path must still reuse the default call context");
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    [Test]
    public void ContextFreeEntryDeadlineUsesOriginalReceiverBudget()
    {
        var clock = new ManualTimeProvider();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), clock);
        var guard = new RpcGeneratedEntryDeadline(deadline, clock);
        clock.Advance(TimeSpan.FromSeconds(29));
        guard.ThrowIfExpired();
        clock.Advance(TimeSpan.FromSeconds(1));
        try
        {
            guard.ThrowIfExpired();
            throw new InvalidOperationException("expired user-code entry was accepted");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
    }

    private static RpcMethodDescriptor PrepareContextDescriptor(ServiceRegistration registration, RpcMethodDescriptor descriptor)
    {
        PreparedServerDispatchFixture.PrepareRegistration(registration, descriptor);
        if (!registration.TryGetPreparedMethod(descriptor.MethodId, out var facts))
            throw new InvalidOperationException("the registration must publish its prepared method");
        return facts.Descriptor;
    }

    private readonly struct DescriptorTerminal : IRpcGeneratedUnaryTerminal<int, int>
    {
        public ValueTask<int> InvokeAsync(int request, SharpLink.Sdk.SharpLinkMetadata? metadata)
            => ValueTask.FromResult(request);
    }

    private sealed class CallContextTestInterceptor : ISharpLinkInterceptor
    {
        internal SharpLinkUnaryCallContext Context;
        internal int Hits;
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Hits++;
            Context = context;
            return next.InvokeAsync(request);
        }
    }

    private sealed class CallContextCountingStub(RpcMethodDescriptor descriptor, bool found) : IRpcStub
    {
        private int _lookupCount;

        internal int LookupCount => Volatile.Read(ref _lookupCount);

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            Interlocked.Increment(ref _lookupCount);
            if (found && methodId == descriptor.MethodId)
            {
                method = new(descriptor, Execute);
                return true;
            }
            method = default;
            return false;
        }

        private static ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output, CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
            => ValueTask.CompletedTask;
    }
}
