using System.Diagnostics.Metrics;
using System.Reflection;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

// MeterListener enables process-wide instruments used by allocation tests.
[NotInParallel]
public sealed class ClientStreamRegistrationTerminalTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false, false, "goaway")]
    [Arguments(false, true, "goaway")]
    [Arguments(true, false, "goaway")]
    [Arguments(true, true, "goaway")]
    [Arguments(false, false, "disconnect")]
    [Arguments(false, true, "disconnect")]
    [Arguments(true, false, "disconnect")]
    [Arguments(true, true, "disconnect")]
    [Arguments(false, false, "cancel")]
    [Arguments(false, true, "cancel")]
    [Arguments(true, false, "cancel")]
    [Arguments(true, true, "cancel")]
    public async Task FirstReadObservesTheWinningTerminalDuringRegistration(
        bool duplex, bool installingRoute, string terminal)
    {
        var transport = new TestClientTransportFactory(ProtocolV2Capabilities.GoAwayRequestBound);
        await using var client = ClientBuilderTestHelper.Build(transport, builder => builder.DisableRequestTimeout());
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var ready = (ClientConnection[])typeof(SharpLinkClient)
            .GetField("_readyConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        var peer = ready[0];
        var table = peer.PendingCalls;
        var manager = peer.Session.StreamManager;
        await using var low = ClientInvokerTestHelper.InvokeServerStreaming(client, prepared).GetAsyncEnumerator();
        var lowMove = low.MoveNextAsync().AsTask();
        var accepted = (await transport.Connection.WaitForSentFrame(ProtocolV2FrameType.Request)
            .WaitAsync(Timeout)).Header.RequestId;

        // Both measurements run synchronously on the registering thread. The first precedes
        // Contains. The second follows BindDispatchState but precedes route publication.
        var instrumentName = installingRoute ? "sharplink.streams.active" : "sharplink.requests.pending";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var registeringThread = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name == instrumentName)
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, delta, _, _) =>
        {
            if (delta == 1 && Environment.CurrentManagedThreadId == Volatile.Read(ref registeringThread) &&
                entered.TrySetResult())
                resume.Wait(Timeout);
        });
        listener.Start();

        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var highMove = Task.Run(async () =>
        {
            var request = default(RpcEmptyRequest);
            var writer = new InputWriter(started);
            var method = new RpcMethodDescriptor(1, 933,
                duplex ? RpcMethodKind.DuplexStreaming : RpcMethodKind.ServerStreaming,
                HasResponsePayload: true, HasClientStreams: duplex, HasMethodTimeout: false,
                MethodTimeout: null, ClientStreamCount: duplex ? 1 : 0);
            var codec = client.RuntimeContext.Codecs.GetCodec<int>();
            var output = duplex
                ? SharpLinkModuleRpcChannel.InvokeDuplexStreamingDeferred(client, null, method,
                    in request, RpcEmptyRequestCodec.Instance, codec, in writer, null, caller.Token, prepared)
                : SharpLinkModuleRpcChannel.InvokeServerStreamingDeferred(client, null, method,
                    in request, RpcEmptyRequestCodec.Instance, codec, null, caller.Token, prepared);
            Volatile.Write(ref registeringThread, Environment.CurrentManagedThreadId);
            try
            {
                await using var reader = output.GetAsyncEnumerator();
                return await reader.MoveNextAsync();
            }
            finally { Volatile.Write(ref registeringThread, 0); }
        });

        var rejection = new SharpLinkException(terminal == "disconnect"
            ? SharpLinkErrorCode.ConnectionClosed : SharpLinkErrorCode.Unavailable, "registration boundary");
        try
        {
            await entered.Task.WaitAsync(Timeout);
            Ensure(table.Count == 2 && manager.ActiveStreamCount == (installingRoute ? 2 : 1),
                "The high ID must be pending at the selected registration boundary.");
            if (terminal == "cancel")
                caller.Cancel();
            else if (terminal == "disconnect")
                table.FailAllPendingRequests(rejection);
            else
                table.ApplyGoAway(accepted, rejection);
        }
        finally { resume.Set(); }

        var failure = await FailureAsync(highMove);
        Ensure(terminal == "cancel" ? failure is OperationCanceledException : ReferenceEquals(failure, rejection),
            $"Unexpected first-read failure: {failure}");
        Ensure(!started.Task.IsCompleted && table.ActiveInputProducerCount == 0,
            "An unpublished duplex request started or retained an input producer.");
        await peer.Session.FlushSendQueueAsync().AsTask().WaitAsync(Timeout);
        Ensure(await transport.Connection.TryReadNextSentFrameAsync(TimeSpan.FromMilliseconds(30)) is null,
            "An unpublished request emitted a head, input frame or cancel.");

        if (terminal == "disconnect")
        {
            Ensure(ReferenceEquals(await FailureAsync(lowMove), rejection),
                "The original stream did not receive the connection failure.");
        }
        else
        {
            Ensure(table.Count == 1 && table.Contains(unchecked((long)accepted)) && manager.ActiveStreamCount == 1,
                "The surviving low ID must own the only route and pending slot.");
            await transport.Connection.InjectInt32ServerStreamItemAsync(accepted, 42);
            Ensure(await lowMove.WaitAsync(Timeout) && low.Current == 42, "Lost the accepted response stream.");
            await low.DisposeAsync();
        }
        Ensure(table.Count == 0 && manager.ActiveStreamCount == 0 && peer.ActiveCallCount == 0 &&
            peer.CallAdmissionReservationCount == 0,
            "A late registration leaked a route or reservation.");
    }

    private readonly struct InputWriter(TaskCompletionSource started) : IRpcClientStreamWriter
    {
        public ValueTask WriteAsync(IRpcClientStreamSink sink, long requestId, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<Exception> FailureAsync(Task<bool> move)
    {
        try { await move.WaitAsync(Timeout); }
        catch (Exception error) when (error is SharpLinkException or OperationCanceledException) { return error; }
        throw new InvalidOperationException("A failed response completed normally.");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
