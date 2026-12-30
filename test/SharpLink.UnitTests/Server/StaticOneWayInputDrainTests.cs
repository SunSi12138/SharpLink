using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using System.Threading.Tasks.Sources;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(true, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, true, true)]
    public async Task StaticOneWayClosesSiblingBeforeRefundAndJoinsActiveCodec(
        bool peer, bool scoped, bool handlerFault)
    {
        await CheckStaticOneWayDrainAsync(peer, scoped, handlerFault, queueContinuation: false);
        await CheckStaticOneWayDrainAsync(peer, scoped, handlerFault, queueContinuation: true);
    }

    private static async Task CheckStaticOneWayDrainAsync(
        bool peer, bool scoped, bool handlerFault, bool queueContinuation)
    {
        const long id = 27;
        var timeout = TimeSpan.FromSeconds(10);
        var input = new Pipe();
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(new CancelThenRecoverStub(), new Pipe().Writer, 1024);
        var runtime = harness.Session.RuntimeContext;
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "static-oneway-drain", input.Reader, output.Writer,
            RpcSessionTestFixture.ServerOptions(runtime), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.FlowControl,
            streamReceiveWindowBytes: 16, connectionReceiveWindowBytes: 64);
        var calls = CreateCallCancellations(runtime);
        var connection = new ServerConnectionState(session, new ServerGeneratedBridge(harness.Server, session, calls),
            calls, default, runtime.TimeProvider)
        { DispatchPeerCalls = peer };
        Ensure(connection.MarkReady(null), "OneWay connection must be ready.");

        using var provider = new ServiceCollection().BuildServiceProvider();
        var service = new OneWayInputService();
        using var releaseCodec = new ManualResetEventSlim();
        var stub = new TwoInputOneWayStub(releaseCodec, queueContinuation);
        await using var registration = scoped
            ? ServiceRegistration.CreatePerCall(typeof(OneWayInputService), stub,
                provider.GetRequiredService<IServiceScopeFactory>(), _ => service, disposeService: true)
            : ServiceRegistration.CreateSingleton(typeof(OneWayInputService), stub, service, ownsService: false);
        var dispatch = new PreparedServerDispatchFixture(harness.Server, connection, registration, methodId: 1);
        var manager = session.StreamManager;

        // The producer may return from SetResult before its continuation runs.
        // Gate the real refund callback, independently of that producer.
        var refund = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refundExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRefund = new ManualResetEventSlim();
        var gate = new AsyncLocal<bool>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name == "sharplink.send.queue.bytes")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, bytes, _, _) =>
        {
            if (gate.Value && bytes > 0 && refund.TrySetResult())
                refundExited.SetResult(releaseRefund.Wait(timeout));
        });
        listener.Start();
        Task? finish = null;
        Task? decoding = null;
        var chunk = new ReadOnlySequence<byte>(new byte[8]);
        gate.Value = true;
        var request = dispatch.DispatchOneWayInput(id, inputCount: 2);
        gate.Value = false;
        try
        {
            await stub.Suspended.Task.WaitAsync(timeout);
            await manager.DispatchChunkAsync(id, 1, chunk);
            decoding = Task.Run(async () => await manager.DispatchChunkAsync(id, 2, chunk));
            await stub.Second.Entered.Task.WaitAsync(timeout);
            finish = Task.Run(() =>
            {
                gate.Value = true;
                stub.Finish(handlerFault);
            });
            await refund.Task.WaitAsync(timeout);
            if (queueContinuation)
                await finish.WaitAsync(timeout);
            await manager.DispatchChunkAsync(id, 2, new ReadOnlySequence<byte>(new byte[4]));
            Ensure(stub.First.Calls == 1 && stub.Second.Calls == 1,
                $"A late sibling frame reached the user codec during the first refund (first={stub.First.Calls}, second={stub.Second.Calls}).");
            Ensure(!refundExited.Task.IsCompleted && !request.IsCompleted && !decoding.IsCompleted,
                "The first refund, the OneWay request and the original decode must still be pending.");
            releaseRefund.Set();
            Ensure(await refundExited.Task.WaitAsync(timeout), "The first input refund timed out before release.");
            await finish.WaitAsync(timeout);
            await stub.ContinuationReturned.Task.WaitAsync(timeout);

            // The handler's continuation has returned. Dispatch is still held by
            // the already-entered codec, independently of remote StreamComplete.
            Ensure(!request.IsCompleted && !decoding.IsCompleted && calls.Count == 1 &&
                connection.ActiveCalls == 1 && harness.GlobalActiveCalls == 1 && service.Disposals == 0,
                "OneWay released its service or physical permit while input 2 was decoding.");
            if (handlerFault)
                manager.CompletePeerStream(id, 2, null);
            releaseCodec.Set();
            await decoding.WaitAsync(timeout);
            await request.WaitAsync(timeout);
            Ensure(connection.ActiveCalls == 0 && calls.Count == 0 && harness.GlobalActiveCalls == 0 &&
                service.Disposals == (scoped ? 1 : 0) && manager.ActiveStreamCount == (handlerFault ? 1 : 2),
                "Local completion must release the physical owners and preserve only unfinished peer routes.");

            // Exceed each receive window without admitting more business data.
            for (var index = 0; index < 4; index++)
            {
                await manager.DispatchChunkAsync(id, 1, chunk);
                if (!handlerFault)
                    await manager.DispatchChunkAsync(id, 2, chunk);
            }
            manager.CompletePeerStream(id, 1, null);
            if (!handlerFault)
                manager.CompletePeerStream(id, 2, null);
            Ensure(manager.ActiveStreamCount == 0 && stub.First.Calls == 1 && stub.Second.Calls == 1,
                "Discard-only routes must refund late credit until the corresponding peer terminal.");
        }
        finally
        {
            releaseRefund.Set();
            releaseCodec.Set();
            if (finish is null)
                stub.Finish(false);
            else
                await finish.WaitAsync(timeout);
            if (decoding is not null)
                await decoding.WaitAsync(timeout);
            await request.WaitAsync(timeout);
            await connection.CloseAsync();
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    private sealed class OneWayInputService : IDisposable
    {
        internal int Disposals;
        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    private sealed class OneWayInputCodec(ManualResetEventSlim? release = null) : IRpcCodec<int>
    {
        internal int Calls;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Serialize(in int value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
        public int Deserialize(in ReadOnlySequence<byte> buffer)
        {
            if (Interlocked.Increment(ref Calls) == 1 && release is not null)
            {
                Entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("The second input codec did not resume.");
            }
            return 1;
        }
    }

    private sealed class TwoInputOneWayStub(ManualResetEventSlim release, bool queueContinuation) : IRpcStub, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _handler = new() { RunContinuationsAsynchronously = queueContinuation };
        internal TaskCompletionSource ContinuationReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Suspended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal OneWayInputCodec First { get; } = new();
        internal OneWayInputCodec Second { get; } = new(release);
        private const long ContractId = 1863;

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            method = methodId == 1
                ? new(new RpcMethodDescriptor(ContractId, methodId,
                    RpcMethodKind.OneWay, false, true, false, null, ClientStreamCount: 2), Execute)
                : default;
            return methodId == 1;
        }

        private ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output,
            CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        {
            _ = bridge.CreateInboundStream(requestId, 1, First, false, cancellationToken);
            _ = bridge.CreateInboundStream(requestId, 2, Second, false, cancellationToken);
            return new ValueTask(this, _handler.Version);
        }

        internal void Finish(bool fail)
        {
            if (fail)
                _handler.SetException(new InvalidOperationException("intentional OneWay handler failure"));
            else
                _handler.SetResult(true);
        }

        public void GetResult(short token) => _handler.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => _handler.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _handler.OnCompleted(arg =>
            {
                try { continuation(arg); }
                finally { ContinuationReturned.TrySetResult(); }
            }, state, token, flags);
            Suspended.TrySetResult();
        }
    }
}
