using System.Threading.Channels;

namespace SharpLink.IntegrationTests;

internal static class PeerNotificationTestExtensions
{
    internal static ValueTask CapturePeer(this TaskCompletionSource<IPeerSession> ready, IPeerSession peer)
    {
        ready.TrySetResult(peer);
        return ValueTask.CompletedTask;
    }

    internal static ValueTask CapturePeer(this ChannelWriter<IPeerSession> writer, IPeerSession peer)
    {
        writer.TryWrite(peer);
        return ValueTask.CompletedTask;
    }
}
