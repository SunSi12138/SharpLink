using System.IO.Pipelines;
using System.Net;
using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

public partial class RpcSessionLifecycleTests
{
    [Test]
    public async Task DisposeShouldJoinPumpCreationBeforeDisposingSessionCancellation()
    {
        var input = new Pipe();
        var output = new Pipe();
        var inner = RpcSessionTestFixture.Transport("pump-publication", input.Reader, output.Writer);
        using var transport = new PumpPublicationTransport(inner);
        var session = new RpcSession(transport, RpcSessionTestFixture.ClientOptions());
        RpcSessionTestFixture.CompleteHandshake(session);
        var terminal = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnDisconnected += exception => terminal.TrySetResult(exception);
        var packet = new BlockingPacketWriter();
        packet.WritePacket(ProtocolV2FrameType.Cancel, ProtocolV2FrameFlags.None, requestId: 1);
        transport.Arm();
        var send = StartSendAsync(session, packet, "sync");
        Task? dispose = null;
        try
        {
            // Output is read inside the pump publication lock, after the initial terminal check.
            await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dispose = LongRunningTestWorker.RunAsync(() => session.DisposeAsync().AsTask());
            var published = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposedBeforePublication = false;
            try
            {
                await dispose.WaitAsync(TimeSpan.FromMilliseconds(100));
                disposedBeforePublication = true;
            }
            catch (TimeoutException) { }
            transport.Release();
            var failure = await send.WaitAsync(TimeSpan.FromSeconds(5));
            await dispose.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!disposedBeforePublication,
                "disposal must join a pump constructor that already owns publication");
            Ensure(ReferenceEquals(failure, published) && failure is SharpLinkException,
                "the late sender observes the authoritative terminal exception, never a disposed CTS");
            Ensure(packet.DisposeCount == 1 && session.QueuedSendBytes == 0 && inner.DisposeCount == 1,
                "the rejected packet, send pump, and transport complete ownership exactly once");
        }
        finally
        {
            transport.Release();
            await CleanupSendRaceAsync(transport.Release, send, session);
            if (dispose is not null)
                await dispose.WaitAsync(TimeSpan.FromSeconds(5));
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    [Test]
    public async Task ReentrantOutputGetterMustNotReplaceThePublishedPump()
    {
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.FlowControl.MaxSendQueueBytes = 32 * 1024)
            .Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe();
        var inner = RpcSessionTestFixture.Transport("nested-pump", input.Reader, output.Writer);
        using var transport = new PumpPublicationTransport(inner);
        var session = new RpcSession(transport, RpcSessionTestFixture.ClientOptions(context));
        RpcSessionTestFixture.CompleteHandshake(session);
        var field = typeof(RpcSession).GetField("_pump", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object? nestedPump = null;
        var packet = new BlockingPacketWriter();
        const int size = 32 * 1024;
        using (packet.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.None, 1))
        {
            packet.GetSpan(size)[..size].Clear();
            packet.Advance(size);
        }
        transport.OnOutput = () =>
        {
            // Force pump creation without racing two writes on the broken path.
            // The data frame is larger than the normal queue's reserved limit.
            try { session.SendPacket(packet); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
            {
                nestedPump = field.GetValue(session);
            }
        };
        try
        {
            await session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(nestedPump is not null && ReferenceEquals(nestedPump, field.GetValue(session)),
                "a nested sender must retain the only pump registered with this session");
            Ensure(packet.DisposeCount == 1 && session.QueuedSendBytes == 0,
                "the nested rejection must return exactly one frame");
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(inner.DisposeCount == 1, "the transport must be disposed once");
        }
        finally
        {
            if (nestedPump is not null && !ReferenceEquals(nestedPump, field.GetValue(session)))
            {
                // Only a broken implementation can leave a second idle pump behind.
                nestedPump.GetType().GetMethod("Stop")!.Invoke(nestedPump, null);
                var join = (ValueTask)nestedPump.GetType().GetMethod("WaitForStopAsync")!.Invoke(nestedPump, null)!;
                await join.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    private sealed class PumpPublicationTransport(ITransportConnection inner) : ITransportConnection, IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private int _armed;
        internal Action? OnOutput;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm() => Volatile.Write(ref _armed, 1);
        internal void Release() => _release.Set();
        public string Id => inner.Id;
        public PipeReader Input => inner.Input;
        public PipeWriter Output
        {
            get
            {
                Interlocked.Exchange(ref OnOutput, null)?.Invoke();
                if (Interlocked.Exchange(ref _armed, 0) != 0)
                {
                    Entered.TrySetResult();
                    if (!_release.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("Pump publication was not released by the test.");
                }
                return inner.Output;
            }
        }
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
        public void Dispose() => _release.Dispose();
    }
}
