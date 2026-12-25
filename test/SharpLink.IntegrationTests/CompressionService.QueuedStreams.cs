namespace SharpLink.IntegrationTests;

public sealed partial class CompressionService
{
    private static int s_streamEntered;
    internal static bool StreamEntered => Volatile.Read(ref s_streamEntered) != 0;

    internal static void ResetOneWay()
    {
        Volatile.Write(ref s_streamEntered, 0);
        Interlocked.Exchange(ref s_oneWay, CreateOneWayCompletion());
    }

    public async ValueTask NotifyStreamBytesAsync(IAsyncEnumerable<byte[]> values)
    {
        Volatile.Write(ref s_streamEntered, 1);
        var total = 0;
        await foreach (var value in values)
            total += value.Length;
        Volatile.Read(ref s_oneWay).TrySetResult(total);
    }

    public async ValueTask NotifyStreamWithHeaderAsync(
        byte[] header,
        IAsyncEnumerable<byte[]> values)
    {
        Volatile.Write(ref s_streamEntered, 1);
        var total = header.Length;
        await foreach (var value in values)
            total += value.Length;
        Volatile.Read(ref s_oneWay).TrySetResult(total);
    }

    public async ValueTask<int> UploadBytesWithHeaderAsync(byte[] header, IAsyncEnumerable<byte[]> values)
    {
        Volatile.Write(ref s_streamEntered, 1);
        return header.Length + await UploadBytesAsync(values);
    }
}
