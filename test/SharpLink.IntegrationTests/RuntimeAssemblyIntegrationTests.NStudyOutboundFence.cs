using System.Collections.Concurrent;
using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public Task NStudyApprovedChangeFencesActuallyQueuedOldHeadsBeforeReady(string transport)
    {
        var probe = new NStudyOutboundProbe();
        return WithNStudyCoordinationPeersAsync(transport, VersionCoordinationPolicy.Manual, twoPeers: false,
            (fixture, trace, ct) => VerifyNStudyOutboundFenceAsync(fixture, trace, probe, ct),
            factory => new NStudyFenceTransportFactory(factory, probe));
    }

    private static async Task VerifyNStudyOutboundFenceAsync(NStudyCoordinationFixture fixture,
        NStudyTrace trace, NStudyOutboundProbe probe, CancellationToken ct)
    {
        var (server, contracts, oldAssembly, newAssembly, oldType, newType, first, _, _) = fixture;
        var (client, session, peer, a1, b1, receiver, b) = first;
        var contract = contracts.ContractType;
        var a = receiver.Service;
        var originalRoute = session.CapturePreparedRoute(a1.Contract);
        var priorBinds = session.ContractBindOperationForDiagnostics;
        var vote = new NStudyManualDecision();
        var deferred = new NStudyDeferredFenceInvocation();
        var activeOriginal = InvokeValueTaskAsync<int>(a, contract, "BlockAsync", ct).AsTask();
        try
        {
            // Already admitted business may outlive the head fence and the update.
            await ReadNStudyTask(oldType, "BlockStarted").WaitAsync(ct);
            var reply = client.NegotiateVersionReplacementAsync(WireVersionInitiator.Server, vote.DecideAsync, ct);
            var replacement = server.StageVersionReplacementAsync(peer, oldAssembly, newAssembly, a1.Contract,
                WireVersionInitiator.Server, static (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(15), ct);
            var change = await vote.Seen.WaitAsync(ct);

            await WaitForNStudyAsync(() => session.QueuedSendBytes == 0, ct);
            probe.Arm(b1);
            var blockingB = b.TouchAsync(1, ct).AsTask();
            await probe.FlushEntered.Task.WaitAsync(ct);
            var heldBytes = session.QueuedSendBytes;
            Ensure(heldBytes > 0 && !blockingB.IsCompleted, "the earlier B was selected, but its real transport flush is held");

            // The generated untimed OneWay can return once the head is actually enqueued.
            await InvokeValueTaskAsync(a, contract, "NotifyAsync", 17, ct);
            var acceptedBytes = session.QueuedSendBytes;
            Ensure(acceptedBytes > heldBytes && NStudyCount(oldType, "Notifications") == 0,
                "old OneWay is in the real queue behind the held B, not already at the peer");

            client.TryReplaceInterceptors([deferred]).RequirePublished();
            var stillBeforePublication = InvokeValueTaskAsync(a, contract, "NotifyAsync", 29, ct).AsTask();
            await deferred.Entered.Task.WaitAsync(ct);
            client.TryReplaceInterceptors([]).RequirePublished();

            var readyPayload = new ArrayBufferWriter<byte>();
            var module = GetDynamicModule(client, contracts.ContractAssembly);
            ContractBindingWire.WriteCoordination(readyPayload, new(VersionCoordinationPhase.Ready, change, module.VersionRegistration));
            var readyBytes = ProtocolV3Constants.HeaderBytes + readyPayload.WrittenCount;
            vote.Approve();
            await WaitForNStudyAsync(() => !originalRoute.IsOpenOn(session) &&
                session.QueuedSendBytes == acceptedBytes + readyBytes, ct);
            Ensure(!reply.IsCompleted && !replacement.IsCompleted &&
                   server.ReadVersionTarget(oldAssembly, a1.Contract) == a1.Target &&
                   NStudyCount(newType, "Created") == 0 && probe.Flushed.IsEmpty,
                "approval closes old enqueue but cannot be real on-wire Ready or remote activation before the writer drains");
            trace.Record("ApprovalQueuedReadyWhileOldHeadStillPhysicallyHeld", a1, b1);

            probe.Release();
            Ensure(await blockingB.WaitAsync(ct) == 101, "the ordinary earlier B frames leave the real writer");
            var resumed = await reply.WaitAsync(ct) ?? throw new InvalidOperationException("Expected exact activation.");
            var frames = probe.Flushed.ToArray();
            var oldIndex = Array.FindIndex(frames, frame => frame.BelongsTo(a1.Routes));
            var readyIndex = Array.FindIndex(frames, frame =>
                frame.Control is { Phase: VersionCoordinationPhase.Ready } control && control.Change == change);
            var bIndex = Array.FindIndex(frames, frame => frame.BelongsTo(b1.Routes));
            Ensure(bIndex >= 0 && oldIndex > bIndex && readyIndex > oldIndex &&
                   frames[oldIndex].Header.Flags.HasFlag(ProtocolV2FrameFlags.OneWay) &&
                   peer.LastAcceptedRequestId == unchecked((long)frames[oldIndex].Header.RequestId) &&
                   resumed.Change == change && resumed.Binding.Target == server.ReadVersionTarget(newAssembly, a1.Contract) &&
                   resumed.Binding.Authority == a1.Authority && !activeOriginal.IsCompleted && !replacement.IsCompleted,
                "the same physical writer emits old head before Ready; receiver observes old RequestId before committing");
            trace.Record("PhysicalFifoEmitsActualOldHeadBeforeExactReady", a1, resumed.Binding);

            deferred.Release();
            try
            {
                await stillBeforePublication.WaitAsync(ct);
                throw new InvalidOperationException("Expected the captured old route to refuse late publication.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }
            Ensure(await InvokeValueTaskAsync<int>(a, contract, "UnaryAsync", 5, ct) == 6 &&
                   await b.TouchAsync(2, ct) == 102 &&
                   probe.Flushed.Count(frame => frame.BelongsTo(a1.Routes)) == 1 &&
                   NStudyCount(newType, "Notifications") == 0 &&
                   session.ContractBindOperationForDiagnostics == priorBinds + 1 && ReferenceEquals(session, NStudyClientSession(client)),
                "a deferred old call cannot publish after Ready or become R2, while new A and unrelated B still work");
            trace.Record("DeferredOldInvocationCannotPublishBehindReady", a1, resumed.Binding);

            oldType.GetMethod("ReleaseBlock")!.Invoke(null, null);
            Ensure(await activeOriginal.WaitAsync(ct) == 42, "original physical R1 need not finish before Ready");
            EnsureReplacementReleased((await replacement.WaitAsync(ct)).Replacement, "R1 later drains once");
        }
        finally
        {
            vote.Approve();
            deferred.Release();
            probe.Release();
            oldType.GetMethod("ReleaseBlock")!.Invoke(null, null);
        }
    }

    private sealed class NStudyDeferredFenceInvocation : ISharpLinkInterceptor
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Release() => _release.TrySetResult();

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Entered.TrySetResult();
            await _release.Task;
            return await next.InvokeAsync(request);
        }
    }

    internal sealed class NStudyOutboundProbe(Func<NStudyWriterFrame, bool>? holdControl = null)
    {
        private RpcMethodRoute[]? _blockingRoutes;
        internal Action<ReadOnlyMemory<byte>>? ObserveBatch { get; init; }
        private int _recording;
        internal bool IsRecording => Volatile.Read(ref _recording) != 0;
        internal TaskCompletionSource FlushEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ContinueFlush { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<NStudyWriterFrame> Flushed { get; } = new();
        internal void Arm(ContractBindAck binding)
        {
            Volatile.Write(ref _blockingRoutes, binding.Routes);
            StartRecording();
        }

        internal void StartRecording() => Volatile.Write(ref _recording, 1);
        internal void Release() => ContinueFlush.TrySetResult();
        internal bool ShouldHold(NStudyWriterFrame frame) =>
            frame.BelongsTo(Volatile.Read(ref _blockingRoutes)) || holdControl?.Invoke(frame) == true;
    }

    internal readonly record struct NStudyWriterFrame(
        ProtocolV2FrameHeader Header, RpcRouteId Route, VersionCoordinationMessage? Control)
    {
        internal bool BelongsTo(RpcMethodRoute[]? routes)
        {
            foreach (var method in routes.AsSpan())
                if (method.RouteId == Route)
                    return true;
            return false;
        }
    }

    private sealed class NStudyFenceTransportFactory(
        IClientTransportFactory inner, NStudyOutboundProbe probe, bool firstOnly = false)
        : IClientTransportFactory
    {
        private int _observed;
        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var connection = await inner.ConnectAsync(cancellationToken);
            return firstOnly && Interlocked.Exchange(ref _observed, 1) != 0
                ? connection : new NStudyFenceConnection(connection, probe);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    internal sealed class NStudyFenceListener(
        IServerTransportListener inner, NStudyOutboundProbe probe, bool firstOnly = false, int skip = 0)
        : IServerTransportListener
    {
        private int _observed;
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            var connection = await inner.AcceptAsync(cancellationToken);
            var index = Interlocked.Increment(ref _observed) - 1;
            return index < skip || firstOnly && index > skip ? connection : new NStudyFenceConnection(connection, probe);
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class NStudyFenceConnection(ITransportConnection inner, NStudyOutboundProbe probe)
        : ITransportConnection
    {
        public string Id => inner.Id;
        public PipeReader Input => inner.Input;
        public PipeWriter Output { get; } = new NStudyFenceWriter(inner.Output, probe);
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    // Observe complete frames delivered to the real transport by RpcSession's writer.
    // Do not generate, re-order, modify or inject protocol bytes.
    private sealed class NStudyFenceWriter(PipeWriter inner, NStudyOutboundProbe probe) : PipeWriter
    {
        private readonly SharpLinkProtocolOptions _limits = new();
        private readonly List<NStudyWriterFrame> _batch = [];
        private Memory<byte> _writeBuffer;

        public override Memory<byte> GetMemory(int sizeHint = 0) => _writeBuffer = inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public override void Advance(int bytes)
        {
            probe.ObserveBatch?.Invoke(_writeBuffer[..bytes]);
            if (probe.IsRecording)
            {
                var buffer = new ReadOnlySequence<byte>(_writeBuffer[..bytes]);
                while (!buffer.IsEmpty)
                {
                    Ensure(ProtocolV2FrameParser.TryReadFrame(ref buffer, _limits, out var header, out var payload),
                        "the real send pump supplies complete frames for this fixture");
                    var route = RpcRouteId.Invalid;
                    VersionCoordinationMessage? control = null;
                    // Compression starts after the plain v3 request route prefix.
                    if (header.Type == ProtocolV2FrameType.Request)
                        Ensure(ProtocolV3FrameParser.TryReadRouteId(ref payload, out route), "expected a valid request route");
                    else if (header.Type == ContractBindingWire.Coordination)
                        control = ContractBindingWire.ReadCoordination(header.RequestId, payload);
                    _batch.Add(new(header, route, control));
                }
            }

            inner.Advance(bytes);
            _writeBuffer = default;
        }

        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            if (_batch.Any(probe.ShouldHold) && probe.FlushEntered.TrySetResult())
                await probe.ContinueFlush.Task.WaitAsync(cancellationToken);
            var result = await inner.FlushAsync(cancellationToken);
            if (!result.IsCanceled && !result.IsCompleted)
                foreach (var frame in _batch)
                    probe.Flushed.Enqueue(frame);
            _batch.Clear();
            return result;
        }

        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
    }
}
