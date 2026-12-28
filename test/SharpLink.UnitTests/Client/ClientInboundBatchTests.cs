using System.Buffers.Binary;
using SharpLink.Client;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class ClientInboundBatchTests
{
    [Test]
    public async Task SuspendedStreamDispatchShouldResumeInOrderAndRetireBeforeLaterFrames()
    {
        var timeout = TimeSpan.FromSeconds(10);
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);
        await client.ConnectAsync();
        var connection = GetOnlyReadyConnection(client);
        var sink = new PausedDispatcher();
        var id = connection.PendingCalls.RegisterStream(PendingCallKind.ServerStreaming, sink, default, default);
        connection.Session.StreamManager.Register(id, 0, sink);
        var wireId = unchecked((ulong)id);
        var peer = transport.Connection;
        try
        {
            // Hold the current read so the next read contains data, EOF and control frames together.
            await peer.InjectInt32ServerStreamItemAsync(wireId, 11);
            await sink.FirstEntered.Task.WaitAsync(timeout);
            await peer.InjectInt32ServerStreamItemAsync(wireId, 22);
            await peer.InjectInt32ServerStreamItemAsync(wireId, 33);
            await peer.InjectFrameAsync(ProtocolV2FrameType.StreamComplete, 0, wireId, new byte[sizeof(ushort)]);
            await peer.InjectInt32ServerStreamItemAsync(wireId, 44);
            await peer.InjectFrameAsync(ProtocolV2FrameType.Ping, 0, 0, new byte[sizeof(long)]);

            sink.ReleaseFirst.SetResult();
            await sink.SecondEntered.Task.WaitAsync(timeout);
            Ensure(sink.Items is [11] && sink.Completions == 0 && connection.PendingCalls.Contains(id),
                "later data and EOF must wait while the second payload is borrowed");
            sink.ReleaseSecond.SetResult();
            await peer.WaitForSentPacket(ProtocolV2FrameType.Pong).WaitAsync(timeout);
            Ensure(sink.Items is [11, 22, 33] && sink.Completions == 1 && sink.Failure is null,
                "one EOF must follow all accepted data and suppress any later items");
            Ensure(!connection.PendingCalls.Contains(id) && connection.Session.StreamManager.ActiveStreamCount == 0 &&
                   connection.Session.IsConnected, "EOF retires the call and stream while the connection stays usable");
        }
        finally
        {
            sink.ReleaseFirst.TrySetResult();
            sink.ReleaseSecond.TrySetResult();
        }
    }

    private sealed class PausedDispatcher : IStreamDispatcher
    {
        internal readonly TaskCompletionSource FirstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SecondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseSecond = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<int> Items = [];
        internal int Completions;
        internal Exception? Failure;

        public async ValueTask DispatchAsync(ReadOnlySequence<byte> payload)
        {
            if (Items.Count == 0)
            {
                FirstEntered.SetResult();
                await ReleaseFirst.Task;
            }
            else if (Items.Count == 1)
            {
                SecondEntered.SetResult();
                await ReleaseSecond.Task;
            }
            Items.Add(BinaryPrimitives.ReadInt32LittleEndian(payload.ToArray()));
        }

        public void Complete(bool isError, string? errorMessage)
            => Complete(isError ? new Exception(errorMessage) : null);

        public void Complete(Exception? exception)
        {
            Completions++;
            Failure = exception;
        }
    }
}
