using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    public Task RuntimeCooperativeAckHoldsOriginalScopeForSuccess() => RuntimeCooperativeAckCoreAsync("success");
    [Test]
    public Task RuntimeCooperativeAckHoldsScopeAfterRemoteCancel() => RuntimeCooperativeAckCoreAsync("cancel");
    [Test]
    public Task RuntimeCooperativeAckHoldsScopeAfterDeadline() => RuntimeCooperativeAckCoreAsync("deadline");
    [Test]
    public Task RuntimeCooperativeInlineAckDoesNotDetachWithoutTransferredScope() => RuntimeCooperativeAckCoreAsync("inline");

    private static async Task RuntimeCooperativeAckCoreAsync(string scenario)
    {
        var remote = scenario == "cancel";
        var timed = scenario == "deadline";
        var inline = scenario == "inline";
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var serverClock = new ManualTimeProvider();
        var clientClock = new ManualTimeProvider();
        var timeout = TimeSpan.FromSeconds(2);
        var wire = new AckWireListener();
        await using var harness = await DynamicHarness.CreateAsync(
            clientTimeProvider: timed ? clientClock : null, requestTimeout: timed ? timeout : null,
            listener: wire, configureServer: builder =>
            {
                if (timed) builder.UseTimeProvider(serverClock);
            });
        using var plugin = PluginBundle.Load("runtime-cooperative-ack-" + scenario, collectible: false);
        const string probe = "SharpLink.DynamicPlugin.RuntimeCooperativeAckProbe";
        var contract = plugin.GetContractType("SharpLink.DynamicPlugin.IRuntimeCooperativeAckProbe");
        Ensure(!plugin.ServiceAssembly.IsCollectible && !contract.IsCollectible, "actual noncollectible runtime registration");
        await RegisterAllAsync(harness, plugin);
        await WaitForRemoteContractManifestAsync(harness.Client, contract);
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
        var server = (SharpLinkServer)harness.Server;
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var module = GetDynamicModule(harness.Server, plugin.ServiceAssembly);
        var call = InvokeValueTaskAsync(proxy, contract, "AcknowledgeAsync", inline,
            remote ? caller.Token : CancellationToken.None).AsTask();
        var requestId = 0L;
        try
        {
            await plugin.GetServiceStaticTask(probe, "HandlerEntered").WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            var handlerToken = (CancellationToken)plugin.ServiceAssembly.GetType(probe, throwOnError: true)!
                .GetProperty("Token")!.GetValue(null)!;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                pending.HasReadyInvocationForDiagnostics != inline && pending.HasDeferredServiceScope != inline &&
                pending.InvocationToken == handlerToken && handlerToken.CanBeCanceled);
            if (remote)
            {
                await caller.CancelAsync();
                try
                {
                    await call.WaitAsync(guard.Token);
                    Ensure(false, "explicit remote cancellation does not become success");
                }
                catch (OperationCanceledException exception) when (caller.IsCancellationRequested &&
                    !guard.IsCancellationRequested && exception.CancellationToken.CanBeCanceled &&
                    exception.CancellationToken.IsCancellationRequested && exception.CancellationToken != guard.Token)
                {
                    Ensure(exception.CancellationToken != caller.Token,
                        "the original dynamic client path used its linked caller/module token");
                }
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                    pending.Reason == ServerCallCancellationReason.RemoteCancel && handlerToken.IsCancellationRequested);
            }

            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            await plugin.GetServiceStaticTask(probe, "DisposalEntered").WaitAsync(guard.Token);
            if (timed)
            {
                serverClock.Advance(timeout);
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                    pending.Reason == ServerCallCancellationReason.DeadlineExceeded && handlerToken.IsCancellationRequested);
            }
            await connection.Session.FlushSendQueueAsync().AsTask().WaitAsync(guard.Token);
            var before = ReadAckWire(wire.Snapshot(), connection, requestId);
            Ensure(before.Count == before.Errors && !call.IsCompletedSuccessfully && module.RemainingCalls == 1 &&
                connection.NStudyBindings.Snapshot().Users == 1 && connection.ActiveCalls == 1 &&
                server.ActiveCallCountForDiagnostics == 1 && plugin.GetServiceStaticInt(probe, "Disposed") == 0,
                "no physical success or release while original provider remains pending");
        }
        finally
        {
            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            plugin.InvokeServiceStatic(probe, "ReleaseDisposal");
        }
        if (!remote)
        {
            if (timed) clientClock.Advance(timeout);
            try
            {
                await call.WaitAsync(guard.Token);
                Ensure(!timed, "deadline must not become an ACK success");
            }
            catch (SharpLinkException exception) when (timed && exception.Code == SharpLinkErrorCode.DeadlineExceeded) { }
        }
        await WaitUntilAsync(() => module.RemainingCalls == 0 && connection.NStudyBindings.Snapshot().Users == 0 &&
            connection.ActiveCalls == 0 && server.ActiveCallCountForDiagnostics == 0 &&
            !connection.CallCancellations.TryGetValue(requestId, out _));
        await connection.Session.FlushSendQueueAsync().AsTask().WaitAsync(guard.Token);
        var after = ReadAckWire(wire.Snapshot(), connection, requestId);
        Ensure(after.Count - after.Errors == (remote || timed ? 0 : 1) && after.Count <= 1 &&
            plugin.GetServiceStaticInt(probe, "Disposed") == 1,
            "no late ACK or duplicate terminal; one physical cleanup");
        Console.WriteLine($"RUNTIME_COOP_ACK {scenario} terminal={after.Count} errors={after.Errors}");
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