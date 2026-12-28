namespace SharpLink.Transport.Quic.Tests;

internal static class ProbeIoSmoke
{
    internal static async Task RunAsync(CancellationToken token)
    {
        using var certs = new TestCertificates();
        var incoming = new ProbeIo();
        var outgoing = new ProbeIo();
        await using var listener = incoming.Wrap(await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token));
        await using var factory = new QuicClientTransportFactory((IPEndPoint)listener.LocalEndPoint!,
            "localhost", certs.Root);
        await using var client = outgoing.Wrap(await factory.ConnectAsync(token));
        byte[] value = [42];
        for (var i = 0; i < 12; i++)
        {
            var flush = await client.Output.WriteAsync(value, token);
            if (flush.IsCompleted || flush.IsCanceled)
                throw new InvalidDataException("Unexpected QUIC probe flush termination.");
        }

        await using var server = await listener.AcceptAsync(token);
        var input = server.Input;
        var data = await input.ReadAtLeastAsync(12, token);
        var prefix = data.Buffer.GetPosition(5);
        input.AdvanceTo(prefix, prefix);
        var tail = await input.ReadAsync(token);
        Task close;
        try
        {
            try
            {
                input.TryRead(out _);
                throw new InvalidDataException("Probe admitted an overlapping read.");
            }
            catch (InvalidOperationException)
            {
            }
            close = input.CompleteAsync().AsTask();
            if (tail.Buffer.Length != 7 || close.IsCompleted)
                throw new InvalidDataException("Probe lost the borrowed suffix.");
        }
        finally
        {
            input.AdvanceTo(tail.Buffer.End);
        }
        await close.WaitAsync(token);
        await server.DisposeAsync();
        await client.DisposeAsync();

        var sent = outgoing.Snapshot().Single();
        var received = incoming.Snapshot().Single();
        if (sent.SessionId != client.Id || received.SessionId != server.Id ||
            sent.FlushedBytes != 12 || received.ConsumedBytes != 12 ||
            sent.FlushWait.Count != 12 || sent.FlushGap.Count != 12 ||
            sent.FlushWait.Longest.Any(sample => sample.Bytes != 1 || sample.Outcome != "ok") ||
            received.ReadHeld.Count < 2 || received.ReadHeld.Count != received.ReadWait.Count ||
            received.ReadGap.Count != received.ReadWait.Count)
            throw new InvalidDataException("Incorrect QUIC probe byte or interval accounting.");

        foreach (var series in new[] { sent.FlushWait, sent.FlushGap, received.ReadWait,
                     received.ReadHeld, received.ReadGap })
        {
            var ticks = series.Longest.Select(sample => sample.Duration).ToArray();
            if (ticks.Length != Math.Min(series.Count, 8) || ticks.Any(t => t < 0) ||
                !ticks.SequenceEqual(ticks.OrderDescending()) || ticks.Sum() > series.Ticks)
                throw new InvalidDataException("Incorrect QUIC probe interval retention.");
        }
    }
}
