using System.Buffers;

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
            sent.Quantum != 0 || sent.PriorityUpdates != 0 ||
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
#if NET11_0_OR_GREATER
        await CheckPriorityAsync(certs, token);
#endif
    }

#if NET11_0_OR_GREATER
    private static async Task CheckPriorityAsync(TestCertificates certs, CancellationToken token)
    {
        const int quantum = 4096;
        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
        await using var factory = new QuicClientTransportFactory(
            (IPEndPoint)listener.LocalEndPoint!, "localhost", certs.Root);
        var activity = new ProbeIo.Activity();
        var observer = new ProbeIo.Observer(activity, 0);
        var start = System.Diagnostics.Stopwatch.Frequency * 2;
        var later = start + System.Diagnostics.Stopwatch.Frequency / 10;
        const int limit = 512 * 1024;
        activity.Reading(0, start);
        activity.Sent(0, start);
        activity.Reading(1, start);
        activity.Reading(2, start - 1);
        activity.Sent(2, start / 4);
        if (observer.Sample(start, 0).Slot != -1)
            throw new InvalidDataException("Self or idle stream detected as a delayed peer.");
        activity.Sent(1, start);
        if (new ProbeIo.Progress(1, start, start, limit).Delayed(start) || observer.Sample(later, limit - 1).Delayed(later) ||
            observer.Sample(later, limit) is not { Slot: 1, ByteDelta: limit } sample || !sample.Delayed(later))
            throw new InvalidDataException("Delay and byte threshold must both be satisfied.");
        activity.Reading(1, later);
        if (observer.Sample(later, limit).ByteDelta != 0)
            throw new InvalidDataException("New read inherited progress from the previous read.");
        activity.Reading(1, 0);
        if (observer.Sample(later, limit).Slot != -1)
            throw new InvalidDataException("Completed read remained visible.");

        var io = new ProbeIo(quantum, "q64");
        var a = (QuicSessionConnection)await factory.ConnectAsync(token);
        await using var first = io.Wrap(a);
        var b = (QuicSessionConnection)await factory.ConnectAsync(token);
        await using var second = io.Wrap(b);
        if (a.PhysicalConnectionId != b.PhysicalConnectionId || a.StreamId == b.StreamId)
            throw new InvalidDataException("Expected two streams sharing a connection.");

        byte[] payload = new byte[3 * quantum];
        Array.Fill(payload, (byte)11);
        await SendAsync(first, payload.AsMemory(0, quantum));
        await using var peer = await listener.AcceptAsync(token);
        await SendAsync(second, new byte[] { 22 });
        await using var sibling = await listener.AcceptAsync(token);
        await SendAsync(first, payload);
        await SendAsync(first, new byte[] { 33 });
        await SendAsync(first, new byte[] { 44 });
        var received = await peer.Input.ReadAtLeastAsync(4 * quantum + 2, token);
        var expected = new byte[4 * quantum + 2];
        Array.Fill(expected, (byte)11);
        expected[^2] = 33;
        expected[^1] = 44;
        if (!received.Buffer.ToArray().AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Priority changes altered stream contents.");
        peer.Input.AdvanceTo(received.Buffer.End);
        var other = await sibling.Input.ReadAtLeastAsync(1, token);
        if (other.Buffer.Length != 1 || other.Buffer.FirstSpan[0] != 22)
            throw new InvalidDataException("Failed to read the sibling stream.");
        sibling.Input.AdvanceTo(other.Buffer.End);
        if (a.SendPriority != QuicStream.DefaultPriority || b.SendPriority != QuicStream.DefaultPriority)
            throw new InvalidDataException("Priority was not restored.");
        // A final write that reaches the boundary cannot count an update.
        await SendAsync(second, payload.AsMemory(0, quantum - 1));
        var rest = await sibling.Input.ReadAtLeastAsync(quantum - 1, token);
        sibling.Input.AdvanceTo(rest.Buffer.End);
        second.Output.GetSpan(1)[0] = 77;
        second.Output.Advance(1);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try
            {
                await second.Output.FlushAsync(cancelled.Token);
                throw new InvalidDataException("A cancelled flush should not rotate stream priority.");
            }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
            {
            }
        }
        second.Output.CancelPendingFlush();
        if (b.TryRotateSendPriority())
            throw new InvalidDataException("A stopped writer rotated stream priority.");
        await first.DisposeAsync();
        await second.DisposeAsync();
        if (a.TryRotateSendPriority() || b.TryRotateSendPriority())
            throw new InvalidDataException("Closed stream priority was changed.");
        var reports = io.Snapshot();
        if (reports is not [{ Quantum: quantum, PriorityUpdates: 2, PriorityChecks.Length: 2, PriorityFailures: 0 },
            { Quantum: quantum, PriorityUpdates: 0, PriorityChecks.Length: 0, PriorityFailures: 0 }])
            throw new InvalidDataException("Expected exactly one update per crossed write boundary.");

        async Task SendAsync(ITransportConnection session, ReadOnlyMemory<byte> data)
        {
            var result = await session.Output.WriteAsync(data, token);
            if (result.IsCanceled || result.IsCompleted)
                throw new InvalidDataException("Priority smoke write did not complete normally.");
        }
    }
#endif
}
