namespace SharpLink.Transport.Quic.Tests;

// A separate process is launched for each arm. Both peers set the same initial
// windows, independently varying either the bidi stream or the entire connection.
internal sealed record ProbeWindow(int ConnectionBytes, int StreamBytes)
{
    internal static ProbeWindow? Selected { get; } =
        Environment.GetEnvironmentVariable("SHARPLINK_QUIC_WINDOW") switch
        {
            null => null,
            "baseline" => new(16 << 20, 64 << 10),
            "stream" => new(16 << 20, 1 << 20),
            "connection" => new(64 << 20, 64 << 10),
            _ => throw new ArgumentException("Unknown QUIC window configuration.")
        };

    internal QuicReceiveWindowSizes Create() => new()
    {
        Connection = ConnectionBytes,
        LocallyInitiatedBidirectionalStream = StreamBytes,
        RemotelyInitiatedBidirectionalStream = StreamBytes
    };
}
