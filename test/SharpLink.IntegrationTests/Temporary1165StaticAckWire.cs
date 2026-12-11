using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class ServiceLifetimeIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Temporary1165StaticInlineAckWaitsForOnePhysicalScopeDisposal(bool fault)
    {
        CallLifetimeProbe.Reset();
        var tail = CallLifetimeProbe.ArmTail(fault, synchronousHandler: true);
        var transport = new AckWireListener();
        var mapper = new LeaseTailExceptionMapper();
        using var logger = new LeaseTailScopeLogger();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var builder = SharpLinkServerBuilder.Create().UseExceptionMapper(mapper).UseLoggerFactory(logger)
            .UseTransport(transport);
        var port = ((IPEndPoint)transport.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(guard.Token);
        await using var client = CreateClient(port);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();

        var acknowledgement = service.AcknowledgeAsync(default).AsTask();
        var terminalObserved = false;
        var requestId = 0L;
        try
        {
            var handler = await tail.HandlerEntered.Task.WaitAsync(guard.Token);
            var disposer = await tail.DisposalEntered.Task.WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            Ensure(ReferenceEquals(handler, disposer), "disposal retains original call context");
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var state) &&
                state.HasReadyInvocationForDiagnostics && !state.HasDeferredServiceScope);
            await connection.Session.FlushSendQueueAsync().AsTask().WaitAsync(guard.Token);
            var before = ReadAckWire(transport.Snapshot(), connection, requestId);
            Ensure(before.Count == 0 && !acknowledgement.IsCompleted && CallLifetimeProbe.Disposed == 0 &&
                connection.ActiveCalls == 1 && server.ActiveCallCountForDiagnostics == 1 &&
                !logger.ScopeExited(requestId).IsCompleted && connection.NStudyBindings.Snapshot().Users == 1,
                "static inline ACK has no physical frame or physical owner release while disposal is pending");
            tail.ReleaseDisposal.TrySetResult();
            try
            {
                await acknowledgement.WaitAsync(guard.Token);
                Ensure(!fault, "cleanup fault cannot send a successful ACK");
            }
            catch (SharpLinkException exception) when (fault)
            {
                Ensure(exception.Code == SharpLinkErrorCode.FailedPrecondition, "original cleanup error must replace ACK");
                var observed = await mapper.Observed.Task.WaitAsync(guard.Token);
                Ensure(ReferenceEquals(observed.Ambient, handler) &&
                    observed.Error is InvalidOperationException { Message: "gated disposal failed" },
                    "original ordered cleanup fault under original request ambient");
            }
            terminalObserved = true;
            Ensure(await logger.ScopeExited(requestId).WaitAsync(guard.Token) is null,
                "log scope closes outside original response context");
            await WaitUntilAsync(() => connection.ActiveCalls == 0 &&
                server.ActiveCallCountForDiagnostics == 0 && connection.NStudyBindings.Snapshot().Users == 0 &&
                !connection.CallCancellations.TryGetValue(requestId, out _));
            await connection.Session.FlushSendQueueAsync().AsTask().WaitAsync(guard.Token);
            var after = ReadAckWire(transport.Snapshot(), connection, requestId);
            Ensure(after.Count == 1 && after.Errors == (fault ? 1 : 0) && CallLifetimeProbe.Disposed == 1,
                "one correct physical terminal frame after one disposal");
            Console.WriteLine($"STATIC_ACK fault={fault} pendingFrames={before.Count} terminalFrames={after.Count} errors={after.Errors}");
        }
        finally
        {
            tail.ReleaseHandler.TrySetResult();
            tail.ReleaseDisposal.TrySetResult();
            if (!terminalObserved)
                try { await acknowledgement.WaitAsync(guard.Token); }
                catch (Exception) { }
        }
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
    }

    private static (int Count, int Errors) ReadAckWire(byte[] bytes, ServerConnectionState connection, long requestId)
    {
        var data = new ReadOnlySequence<byte>(bytes);
        var protocol = connection.Session.RuntimeContext.Protocol;
        var count = 0;
        var errors = 0;
        while (ProtocolV2FrameParser.TryReadFrame(ref data, protocol, out var frame, out _))
        {
            if (unchecked((long)frame.RequestId) != requestId || frame.Type != ProtocolV2FrameType.Response)
                continue;
            count++;
            if ((frame.Flags & ProtocolV2FrameFlags.Error) != 0)
                errors++;
        }
        return (count, errors);
    }

    private sealed class AckWireListener : IServerTransportListener
    {
        private readonly SocketServerTransportListener _inner = new(new IPEndPoint(IPAddress.Loopback, 0));
        private AckWireWriter? _writer;
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken token = default)
        {
            var inner = await _inner.AcceptAsync(token);
            var writer = new AckWireWriter(inner.Output);
            if (Interlocked.CompareExchange(ref _writer, writer, null) is not null)
            {
                await inner.DisposeAsync();
                throw new InvalidOperationException("Only the original connection is permitted in this test.");
            }
            return new AckWireConnection(inner, writer);
        }

        public byte[] Snapshot() => Volatile.Read(ref _writer)!.Snapshot();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class AckWireConnection(ITransportConnection inner, AckWireWriter output) : ITransportConnection
    {
        public string Id => inner.Id;
        public PipeReader Input => inner.Input;
        public PipeWriter Output => output;
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class AckWireWriter(PipeWriter inner) : PipeWriter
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
