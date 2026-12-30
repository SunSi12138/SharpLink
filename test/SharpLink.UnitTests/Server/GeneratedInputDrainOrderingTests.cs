using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GeneratedInputsCloseAllCodecsBeforeSecondInputRefund(bool deferred)
    {
        const long requestId = 87;
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseTransport(new IdleListener()).Build();
        using var context = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe();
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "generated-input-order", input.Reader, output.Writer,
            RpcSessionTestFixture.ServerOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.FlowControl,
            streamReceiveWindowBytes: 16, connectionReceiveWindowBytes: 64);
        var calls = CreateCallCancellations(context);
        var bridge = new ServerGeneratedBridge(server, session, calls);
        using var state = ServerCallCancellationState.Rent(requestId, default, context.TimeProvider,
            CancellationToken.None, CancellationToken.None, supportsCooperativeCancellation: true);
        state.SetEarlyInputStreamCount(2);
        calls.Set(requestId, state);
        var manager = session.StreamManager;
        if (deferred)
            manager.ReserveUnboundedPreAdmissionStreams(requestId, 2, context.Buffers);
        var first = new InputOrderingCodec();
        var second = new InputOrderingCodec();
        _ = bridge.CreateInboundStream(requestId, 1, first, false, default);
        _ = bridge.CreateInboundStream(requestId, 2, second, false, default);
        // TrackGeneratedInput pushes at the head. Input 2 will dispose first,
        // synchronously returning enough buffered credit to send WindowUpdate.
        await manager.DispatchChunkAsync(requestId, 2, new ReadOnlySequence<byte>(new byte[8]));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var cleanup = new AsyncLocal<bool>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name == "sharplink.send.queue.bytes")
                owner.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, bytes, _, _) =>
        {
            if (cleanup.Value && bytes > 0 && entered.TrySetResult() && !release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Generated stream cleanup did not resume.");
        });
        meter.Start();

        var finish = Task.Run(async () =>
        {
            cleanup.Value = true;
            await bridge.FinishGeneratedInputsAsync(requestId);
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await manager.DispatchChunkAsync(requestId, 1, new ReadOnlySequence<byte>(new byte[4]));
            Ensure(!finish.IsCompleted && manager.ActiveStreamCount == 2,
                "The second input refund must still be holding up physical completion.");
            Ensure(second.Calls == 1 && first.Calls == 0,
                "A late sibling frame entered the user codec after the invocation had returned.");
            release.Set();
            await finish.WaitAsync(TimeSpan.FromSeconds(10));
            Ensure(manager.ActiveStreamCount == 0 && state.TakeGeneratedInputs() is null,
                "The generated input owners and routes must retire together.");
        }
        finally
        {
            release.Set();
            try { await finish.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally
            {
                calls.TryRemove(requestId, state);
                await session.DisposeAsync();
                await input.Writer.CompleteAsync();
                await output.Reader.CompleteAsync();
            }
        }
    }

    [Test]
    [NotInParallel]
    public async Task ClosingAStaleGeneratedReaderCannotCloseANewInputOnTheSameRental()
    {
        var manager = new StreamManager();
        var codec = new InputOrderingCodec();
        var old = PooledAsyncStreamDispatcher<InputMarker>.Rent(default, codec);
        var reader = new PooledAsyncStreamDispatcher<InputMarker>.Reader(old, old.CapturePhysicalLeaseGeneration());
        manager.Register(1, 1, old);
        manager.CompletePeerStream(1, 1, null);
        await reader.DisposeAsync();

        await using var fresh = PooledAsyncStreamDispatcher<InputMarker>.Rent(default, codec);
        Ensure(ReferenceEquals(old, fresh), "The test must reuse the exact buffer.");
        manager.Register(2, 1, fresh);
        try
        {
            reader.CloseAdmission();
            await manager.DispatchChunkAsync(2, 1, new ReadOnlySequence<byte>(new byte[4]));
            Ensure(codec.Calls == 1, "A stale admission close affected the new generation.");
        }
        finally { manager.CompletePeerStream(2, 1, null); }
    }

    private readonly struct InputMarker { }

    private sealed class InputOrderingCodec : IRpcCodec<InputMarker>
    {
        internal int Calls;
        public void Serialize(in InputMarker value, IBufferWriter<byte> writer) => throw new NotSupportedException();
        public InputMarker Deserialize(in ReadOnlySequence<byte> bytes)
        {
            Interlocked.Increment(ref Calls);
            return default;
        }
    }
}
