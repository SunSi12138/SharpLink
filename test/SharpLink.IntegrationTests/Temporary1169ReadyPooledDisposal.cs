using System.IO.Pipelines;
using System.Reflection;
using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    public Task RuntimeReadyDisposalReturnsAckLeaseReceiptOnce() => ReadyDisposalReceiptAsync("ack");
    [Test]
    public Task RuntimeReadySampledPayloadCancellationConsumesLeaseReceipt() => ReadyDisposalReceiptAsync("cancel");
    [Test]
    public Task RuntimeReadyProviderFaultKeepsIdentityAndConsumesLeaseReceipt() => ReadyDisposalReceiptAsync("fault");
    [Test]
    public Task RuntimeReadyUncachedObserverKeepsOriginalDisposalReceipt() => ReadyDisposalReceiptAsync("uncached");

    private static async Task ReadyDisposalReceiptAsync(string scenario)
    {
        var cancel = scenario == "cancel";
        var fault = scenario == "fault";
        var uncached = scenario == "uncached";
        var payload = cancel || fault;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        using var caller = new CancellationTokenSource();
        using var listener = cancel ? new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "SharpLink.Server",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded
        } : null;
        if (listener is not null) ActivitySource.AddActivityListener(listener);
        var mapper = new ReadyReceiptMapper();
        var wire = new AckWireListener();
        await using var harness = await DynamicHarness.CreateAsync(
            configureServer: b => b.UseExceptionMapper(mapper), listener: wire);
        using var plugin = PluginBundle.Load("runtime-ready-receipt-" + scenario, collectible: false);
        const string probe = "SharpLink.DynamicPlugin.RuntimeReadyPooledDisposalProbe";
        var type = plugin.ServiceAssembly.GetType(probe, throwOnError: true)!;
        type.GetProperty("Fault")!.SetValue(null, fault);
        var contract = plugin.GetContractType("SharpLink.DynamicPlugin.IRuntimeReadyPooledDisposalProbe");
        await RegisterAllAsync(harness, plugin);
        await WaitForRemoteContractManifestAsync(harness.Client, contract);
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
        var server = (SharpLinkServer)harness.Server;
        var module = GetDynamicModule(server, plugin.ServiceAssembly);
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var method = payload ? "PayloadAsync" : "AcknowledgeAsync";
        var input = cancel ? caller.Token : CancellationToken.None;
        var call = payload ? (Task)InvokeValueTaskAsync<int>(proxy, contract, method, input).AsTask()
            : InvokeValueTaskAsync(proxy, contract, method, input).AsTask();
        var watch = 0L;
        var disposition = default(ValueTask);
        object? source = null;
        short token = 0;
        try
        {
            await plugin.GetServiceStaticTask(probe, "HandlerEntered").WaitAsync(guard.Token);
            watch = connection.LastAcceptedRequestId;
            Ensure((bool)type.GetProperty("WasSampled")!.GetValue(null)! == cancel, "actual sampling mode");
            var originalToken = (CancellationToken)type.GetProperty("Token")!.GetValue(null)!;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(watch, out var live) &&
                live.HasReadyInvocationForDiagnostics && live.HasDeferredServiceScope &&
                live.InvocationToken == originalToken && originalToken.CanBeCanceled &&
                SReadyCallback.GetValue(live) is not null);
            if (uncached)
            {
                Ensure(connection.CallCancellations.TryGetValue(watch, out var pending), "physical owner still waiting");
                // The already registered one-shot still holds its delegate. Remove the owner's cached reference
                // only to exercise the branch which cannot assume prior observer construction.
                SReadyCallback.SetValue(pending, null);
            }
            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            await plugin.GetServiceStaticTask(probe, "DisposalEntered").WaitAsync(guard.Token);
            await WaitUntilAsync(() =>
            {
                if (!connection.CallCancellations.TryGetValue(watch, out var owner) ||
                    owner.HasDeferredServiceScope || !owner.HasReadyInvocationForDiagnostics)
                    return false;
                disposition = (ValueTask)SReadyReceipt.GetValue(owner)!;
                source = SValueTaskObject.GetValue(disposition);
                token = (short)SValueTaskToken.GetValue(disposition)!;
                return uncached ? source is Task : source is IValueTaskSource &&
                    source.GetType().FullName!.Contains("DisposeCallScopePooledAsync", StringComparison.Ordinal);
            });
            if (!uncached)
                Ensure(((IValueTaskSource)source!).GetStatus(token) == ValueTaskSourceStatus.Pending,
                    "the private pooled lease disposal really suspends");
            if (cancel)
            {
                await caller.CancelAsync();
                try
                {
                    await call.WaitAsync(guard.Token);
                    Ensure(false, "remote cancellation may not publish a successful result");
                }
                catch (OperationCanceledException exception) when (caller.IsCancellationRequested &&
                    !guard.IsCancellationRequested && exception.CancellationToken.CanBeCanceled &&
                    exception.CancellationToken.IsCancellationRequested && exception.CancellationToken != guard.Token) { }
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(watch, out var owner) &&
                    owner.Reason == ServerCallCancellationReason.RemoteCancel && originalToken.IsCancellationRequested);
            }
            await connection.Session.FlushSendQueueAsync().AsTask().WaitAsync(guard.Token);
            var before = ReadAckWire(wire.Snapshot(), connection, watch);
            Ensure(before.Count == before.Errors && !call.IsCompletedSuccessfully && module.RemainingCalls == 1 &&
                connection.ActiveCalls == 1 && connection.NStudyBindings.Snapshot().Users == 1 &&
                (int)type.GetField("DisposalGets")!.GetValue(null)! == 0,
                "no early success, loss of ownership, or consumption before held provider cleanup");
        }
        finally
        {
            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            plugin.InvokeServiceStatic(probe, "ReleaseDisposal");
        }
        if (!cancel)
        {
            try { await call.WaitAsync(guard.Token); Ensure(!fault, "provider failure must not yield success"); }
            catch (SharpLinkException exception) when (fault && exception.Code == SharpLinkErrorCode.FailedPrecondition)
            {
                Ensure(ReferenceEquals(await mapper.Error.Task.WaitAsync(guard.Token),
                    type.GetField("ExpectedFailure")!.GetValue(null)), "preserve the original cleanup exception object");
            }
        }
        await WaitUntilAsync(() => module.RemainingCalls == 0 && connection.ActiveCalls == 0 &&
            connection.NStudyBindings.Snapshot().Users == 0 && !connection.CallCancellations.TryGetValue(watch, out _));
        await connection.Session.FlushSendQueueAsync().AsTask().WaitAsync(guard.Token);
        var after = ReadAckWire(wire.Snapshot(), connection, watch);
        Ensure(after.Count - after.Errors == (cancel || fault ? 0 : 1) && after.Count <= 1 &&
            (int)type.GetField("DisposalGets")!.GetValue(null)! == 1 &&
            (int)type.GetField("DisposalBegins")!.GetValue(null)! == 1,
            "one provider disposal and consume; no duplicate or late physical success");
        if (!uncached)
            Ensure(ReadPooledReceiptGeneration(source!) == unchecked((short)(token + 1)),
                "the actual .NET pooled lease receipt was consumed and reset exactly once");
    }

    private static readonly BindingFlags ReceiptFlags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo SReadyCallback = typeof(ServerCallCancellationState).GetField("_readyInvocationContinuation", ReceiptFlags)!;
    private static readonly FieldInfo SReadyReceipt = typeof(ServerCallCancellationState).GetField("_detachedResponse", ReceiptFlags)!;
    private static readonly FieldInfo SValueTaskObject = typeof(ValueTask).GetField("_obj", ReceiptFlags)!;
    private static readonly FieldInfo SValueTaskToken = typeof(ValueTask).GetField("_token", ReceiptFlags)!;

    private static short ReadPooledReceiptGeneration(object box)
    {
        for (Type? t = box.GetType(); t is not null; t = t.BaseType)
        {
            var core = t.GetField("_valueTaskSource", ReceiptFlags | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (core is null) continue;
            var coreObject = core.GetValue(box)!;
            return (short)coreObject.GetType().GetProperty("Version")!.GetValue(coreObject)!;
        }
        throw new InvalidOperationException("ready owner did not hold the expected .NET pooled receipt");
    }

    private sealed class ReadyReceiptMapper : IRpcExceptionMapper
    {
        internal TaskCompletionSource<Exception> Error { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SharpLinkException Map(Exception error, SharpLinkServerInvocationContext context)
        {
            Error.TrySetResult(error);
            return new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "provider cleanup failed");
        }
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