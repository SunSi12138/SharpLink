using System.IO.Pipelines;
using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class GeneratedUnaryResultOwnerTests
{
    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ActualGeneratedUnaryRetainsPhysicalOwnersAcrossShutdown(bool ready, bool stopServer)
    {
        var implementation = new GeneratedOwnerShutdownService();
        var listener = new RecordingListener();
        var builder = SharpLinkServerBuilder.Create().UseTransport(listener)
            .ReplaceService<IGeneratedOwnerShutdownService>(implementation);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await using var client = SharpClientBuilder.Create().DisableRequestTimeout()
            .UseTcp("127.0.0.1", port).Build();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<IGeneratedOwnerShutdownService>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var limits = connection.Session.RuntimeContext.Protocol;
        var buffers = connection.Session.RuntimeContext.Buffers;
        var source = implementation.Source;
        // Prewarm the dedicated closed generated pool under a deliberately
        // non-neutral context so the test can identify the exact available owner
        // before the server rents it. The real RPC still chooses its normal route.
        var expectedOwner = PrepareShutdownOwner();
        var clientCall = (ready ? service.PlainAsync() : service.ContextAsync()).AsTask();
        var published = false;
        var leaseHeld = false;
        ServerCallCancellationLease lease = default;
        Task? shutdown = null;
        try
        {
            await source.Registered.Task.WaitAsync(guard.Token);
            var owner = expectedOwner;
            Require(source.MatchesRegisteredOwner(owner),
                "the real generated stub rented the prewarmed owner, through its actual delegate or builder registration");
            Require(owner.GetType().DeclaringType!.DeclaringType!.Name.StartsWith("__Stub_", StringComparison.Ordinal),
                "registration comes from the actual generated stub");
            var slots = SlotsOf(owner);
            var writer = (PooledByteBufferWriter)ReadOwnerField(owner, "_output")!;
            long requestId = 0;
            ServerCallCancellationState? state = null;
            Require(SpinWait.SpinUntil(() =>
            {
                requestId = connection.LastAcceptedRequestId;
                return connection.CallCancellations.TryGetValue(requestId, out state) &&
                    ReadOwnerField(state, "_detachedServer") is not null &&
                    state.HasReadyInvocationForDiagnostics == ready;
            }, TimeSpan.FromSeconds(5)), "actual read loop selected the requested ready/fallback owner");
            var pending = state!;
            lease = pending.CaptureLease(requestId);
            leaseHeld = lease.TryAcquire();
            Require(leaseHeld, "hold the original call generation for final inspection");
            Require(implementation.SawCallContext == !ready &&
                source.Consumptions == 0 && server.ActiveCallCountForDiagnostics == 1 &&
                connection.ActiveCalls == 1 && connection.PreparedBindings.Snapshot().Users == 1 &&
                (int)ReadOwnerField(writer, "_active")! == 1 &&
                !slots.Cast<object?>().Any(x => ReferenceEquals(x, owner)),
                "generated result, frame writer, capacity and binding physically retained");

            shutdown = stopServer ? server.StopAsync(TimeSpan.Zero).AsTask() : connection.CloseAsync().AsTask();
            Require(SpinWait.SpinUntil(() => connection.ConnectionToken.IsCancellationRequested,
                TimeSpan.FromSeconds(5)), "original connection closed");
            Require(SpinWait.SpinUntil(() => pending.Reason ==
                (stopServer ? ServerCallCancellationReason.ServerStopping : ServerCallCancellationReason.ConnectionClosed),
                TimeSpan.FromSeconds(5)), "shutdown terminal winner established while invocation is pending");
            Require(source.Consumptions == 0 && server.ActiveCallCountForDiagnostics == 1 &&
                connection.ActiveCalls == 1 && connection.PreparedBindings.Snapshot().Users == 1 &&
                (int)ReadOwnerField(writer, "_active")! == 1,
                "shutdown cannot release live generated invocation resources");

            source.Complete(42);
            published = true;
            await shutdown.WaitAsync(guard.Token);
            try { await clientCall.WaitAsync(guard.Token); }
            catch (Exception) when (clientCall.IsFaulted || clientCall.IsCanceled) { }
            Require(clientCall.IsFaulted || clientCall.IsCanceled, "client cannot receive a late successful RPC");
            Require(SpinWait.SpinUntil(() => server.ActiveCallCountForDiagnostics == 0 &&
                connection.ActiveCalls == 0 && connection.CallCancellations.Count == 0 &&
                connection.PreparedBindings.Snapshot().Users == 0 &&
                ReadOwnerField(pending, "_detachedServer") is null &&
                ReadOwnerField(pending, "_detachedRequestScope") is null &&
                slots.Cast<object?>().Count(x => ReferenceEquals(x, owner)) == 1 &&
                (int)ReadOwnerField(writer, "_active")! == 0, TimeSpan.FromSeconds(5)),
                "generated owner and physical writer/capacity/binding/map drain after completion");
            Require(source.Registrations == 1 && source.Consumptions == 1 &&
                pending.RequestId == requestId && !lease.TryAcquire(),
                "one original result consumption; disposed generation cannot be reacquired");
            foreach (var name in new[] { "_context", "_codec", "_output" })
                Require(ReadOwnerField(owner, name) is null, "returned generated owner cleared " + name);
            Require(Equals(ReadOwnerField(owner, "_task"), default(ValueTask<int>)),
                "returned generated owner cleared its handler");
            if (ReadOwnerField(buffers, "_pool") is System.Collections.IEnumerable queue)
                Require(queue.Cast<object>().Count(x => ReferenceEquals(x, writer)) <= 1,
                    "writer cannot appear twice in retention queue");
            await connection.ServiceCleanupTask.WaitAsync(guard.Token);
            var bytes = new ReadOnlySequence<byte>(listener.Snapshot());
            while (ProtocolV2FrameParser.TryReadFrame(ref bytes, limits, out var header, out _))
                Require(unchecked((long)header.RequestId) != requestId ||
                    header.Type != ProtocolV2FrameType.Response,
                    "no response frame from the original invocation after shutdown");
            Require(bytes.IsEmpty, "all recorded server output parsed at shutdown");
        }
        finally
        {
            if (!published)
                source.Complete(42);
            if (leaseHeld)
                lease.ReleaseUse();
            if (shutdown is not null)
                await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static object PrepareShutdownOwner()
    {
        var ambient = new AsyncLocal<int> { Value = 123 };
        try
        {
            var write = Bind<int>(typeof(IGeneratedOwnerShutdownService));
            var input = new Input<int>();
            var writer = new ArrayBufferWriter<byte>();
            var result = write(input.ValueTask, new IntCodec(ambient, false), writer, false);
            var owner = input.RegisteredOwner;
            input.Complete(7);
            result.GetAwaiter().GetResult();
            Require(input.Consumptions == 1 &&
                SlotsOf(owner).Cast<object?>().Count(item => item is not null) == 1 &&
                SlotsOf(owner).Cast<object?>().Count(item => ReferenceEquals(item, owner)) == 1,
                "one known owner in the dedicated shutdown pool");
            return owner;
        }
        finally { ambient.Value = 0; }
    }

    private static object? ReadOwnerField(object value, string name)
        => (value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(value.GetType().FullName, name)).GetValue(value);

    private sealed class RecordingListener : IServerTransportListener
    {
        private readonly SocketServerTransportListener _inner = new(new IPEndPoint(IPAddress.Loopback, 0));
        private RecordingWriter? _writer;
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken token = default)
        {
            var inner = await _inner.AcceptAsync(token);
            var writer = new RecordingWriter(inner.Output);
            if (Interlocked.CompareExchange(ref _writer, writer, null) is not null)
            {
                await inner.DisposeAsync();
                throw new InvalidOperationException("Only the original connection is permitted in this test.");
            }
            return new RecordingConnection(inner, writer);
        }

        public byte[] Snapshot() => Volatile.Read(ref _writer)!.Snapshot();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class RecordingConnection(ITransportConnection inner, RecordingWriter output) : ITransportConnection
    {
        public string Id => inner.Id;
        public PipeReader Input => inner.Input;
        public PipeWriter Output => output;
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class RecordingWriter(PipeWriter inner) : PipeWriter
    {
        private readonly Lock _gate = new();
        private readonly ArrayBufferWriter<byte> _recorded = new();
        private Memory<byte> _last;
        public override Memory<byte> GetMemory(int sizeHint = 0) => _last = inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        public override void Advance(int bytes)
        {
            lock (_gate)
                _recorded.Write(_last.Span[..bytes]);
            inner.Advance(bytes);
            _last = default;
        }
        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask<FlushResult> FlushAsync(CancellationToken token = default) => inner.FlushAsync(token);
        public byte[] Snapshot()
        {
            lock (_gate)
                return _recorded.WrittenSpan.ToArray();
        }
    }
}

[RpcContract]
public interface IGeneratedOwnerShutdownService : IService
{
    [NonCancellable]
    ValueTask<int> PlainAsync();
    [NonCancellable]
    ValueTask<int> ContextAsync(SharpLinkCallContextSnapshot? context = null);
}

[RpcService]
public sealed class GeneratedOwnerShutdownService : IGeneratedOwnerShutdownService
{
    internal GeneratedUnaryResultOwnerTests.Input<int> Source { get; } = new();
    internal bool SawCallContext { get; private set; }
    public ValueTask<int> PlainAsync()
    {
        SawCallContext = SharpLinkCallContext.Current is not null;
        return Source.ValueTask;
    }
    public ValueTask<int> ContextAsync(SharpLinkCallContextSnapshot? context = null)
    {
        SawCallContext = context is not null && ReferenceEquals(context, SharpLinkCallContext.Current);
        return Source.ValueTask;
    }
}
