using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;

namespace SharpLink.Transport.Quic.Tests;

// Run precisely the same byte and lifetime assertions on loopback and across a
// process boundary. An out-of-band barrier lets the reader stop draining while
// the writer is live, including after an optional write half-close.
internal static partial class TransportCases
{
    private static readonly byte[] Header = [42, 8, 16, 32, 1, 0, 0, 0, 0, 0, 0, 0, 9, 0, 0, 0];
    private static readonly byte[] Payload = Enumerable.Range(0, 128 * 1024 + 3)
        .Select(static i => (byte)(i * 17 + i / 251)).ToArray();

    private static void Passed(string name, string mode) =>
        Console.WriteLine($"TRANSPORT_PASS backend={name} mode={mode} header={Header.Length} body={Payload.Length} " +
            "oversize=rejected prefix=verified pressure=cancelled teardown=complete");

    private static async Task JoinAsync(Task server, Task client, CancellationTokenSource lifetime, Action? abort = null)
    {
        // A failed dial must wake a pending accept. Drain both operations before
        // releasing the listener and preserve the exception that caused the failure.
        var both = Task.WhenAll(server, client);
        try
        {
            var first = await Task.WhenAny(server, client).WaitAsync(lifetime.Token);
            await first;
            await both.WaitAsync(lifetime.Token);
        }
        catch
        {
            await lifetime.CancelAsync();
            abort?.Invoke();
            await both.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    private static async Task RunCallerAsync(IClientTransportFactory client, Pressure pressure, Func<Task> resume, CancellationToken token)
    {
        await using var caller = await client.ConnectAsync(token);
        ReadOnlyMemory<byte>[] segments = [new byte[] { 1 }, default, new byte[] { 2, 3 }];
        try
        {
            await caller.WriteBatchAsync(segments, 2, token);
            throw new InvalidDataException("An oversized batch was submitted.");
        }
        catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.ResourceExhausted) { }
        var cancelled = new CancellationToken(canceled: true);
        try
        {
            await caller.WriteBatchAsync(segments, 3, cancelled);
            throw new InvalidDataException("A pre-cancelled batch was submitted.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelled) { }

        // The first write makes an inbound QUIC stream visible. On Windows a
        // pipe flush can wait for a concurrent reader in the other half.
        CheckFlush(await caller.WriteBatchAsync(segments, 3, token));
        await client.DisposeAsync();
        foreach (var value in Header)
        {
            await ReadExactlyAsync(caller, [value], token);
            CheckFlush(await caller.Output.WriteAsync(new byte[] { (byte)~value }, token));
        }
        await ReadExactlyAsync(caller, [6], token);
        ReadOnlyMemory<byte>[] body = [
            Payload.AsMemory(0, 1), Payload.AsMemory(1, 4095), default, Payload.AsMemory(4096, 65537),
            Payload.AsMemory(69633)
        ];
        CheckFlush(await caller.WriteBatchAsync(body, Payload.Length, token));
        await ReadMarkerAsync(caller, 7, token);
        if (pressure != Pressure.DrainBatch && caller is IHalfCloseTransport half)
            await half.CompleteWritesAsync(token);
        await ReadMarkerAsync(caller, 9, token);
        if (pressure != Pressure.Race)
        {
            await ReadPartialBatchAsync(caller, pressure, resume, token);
            await caller.DisposeAsync();
            return;
        }
        // The first prefix is checked before deliberately stalling the reader.
        await ReadExactlyAsync(caller, Payload[..4096], token);
        await resume();
        await caller.DisposeAsync();
    }

    private static async Task RunServerAsync(IServerTransportListener listener, Pressure pressure, Task held, Action resume, CancellationToken token)
    {
        await using var remote = await AcceptAsync(listener, token);
        await ReadExactlyAsync(remote, [1, 2, 3], token);
        await listener.DisposeAsync();
        // The acknowledgement forces a read and a flush between every header
        // byte. A single coalesced delivery cannot satisfy this test.
        foreach (var value in Header)
        {
            CheckFlush(await remote.Output.WriteAsync(new byte[] { value }, token));
            await ReadExactlyAsync(remote, [(byte)~value], token);
        }
        CheckFlush(await remote.Output.WriteAsync(new byte[] { 6 }, token));
        await ReadExactlyAsync(remote, Payload, token);
        CheckFlush(await remote.Output.WriteAsync(new byte[] { 7 }, token));
        if (pressure != Pressure.DrainBatch && remote is IHalfCloseTransport)
        {
            var end = await remote.Input.ReadAsync(token);
            var closed = end.IsCompleted && !end.IsCanceled && end.Buffer.IsEmpty;
            remote.Input.AdvanceTo(end.Buffer.End);
            if (!closed) throw new InvalidDataException("Missing half-close.");
        }
        CheckFlush(await remote.Output.WriteAsync(new byte[] { 9 }, token));
        if (pressure != Pressure.Race)
        {
            try { await WritePartialBatchAsync(remote, pressure, held, resume, token); }
            catch
            {
                // A transport that accepted the entire batch can wait for the
                // peer to drain in DisposeAsync. Do not hide the assertion.
                resume();
                throw;
            }
            await remote.DisposeAsync();
            return;
        }
        // The client verifies this prefix and stops reading. Wait until a write
        // is outstanding before racing cancellation against peer disposal.
        CheckFlush(await remote.Output.WriteAsync(Payload.AsMemory(0, 4096), token));
        await held.WaitAsync(token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() => SendUntilCancelledAsync(remote, pending, stop.Token), token);
        if (await Task.WhenAny(pending.Task, writer) == writer)
        {
            await writer;
            throw new InvalidDataException("The writer exited without an outstanding flush.");
        }
        var cancellation = stop.CancelAsync();
        resume();
        await Task.WhenAll(cancellation, writer);
        token.ThrowIfCancellationRequested();
        if (remote is not IHalfCloseTransport)
            await ObserveDisconnectAsync(remote, token);
        await remote.DisposeAsync();
    }

    // The two marker bytes and pressure payload can be coalesced. Consume
    // exactly one byte and retain the rest for the next reader lease.
    private static async Task ReadMarkerAsync(ITransportConnection caller, byte expected, CancellationToken token)
    {
        var reply = await caller.Input.ReadAtLeastAsync(1, token);
        var consumed = reply.Buffer.Start;
        try
        {
            if (reply.IsCanceled || reply.Buffer.Length < 1 || reply.Buffer.Slice(0, 1).ToArray()[0] != expected)
                throw new InvalidDataException("Missing reply marker.");
            consumed = reply.Buffer.GetPosition(1);
        }
        finally { caller.Input.AdvanceTo(consumed); }
    }

    private static async Task SendUntilCancelledAsync(ITransportConnection carrier, TaskCompletionSource pending,
        CancellationToken token)
    {
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var write = carrier.Output.WriteAsync(Payload, token);
                if (!write.IsCompleted) pending.TrySetResult();
                var flush = await write;
                if (flush.IsCanceled || flush.IsCompleted)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidDataException("Writer closed before cancellation.");
                }
            }
        }
        catch (Exception error) when (token.IsCancellationRequested && error is
            OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        { }
    }

    private static async Task ObserveDisconnectAsync(ITransportConnection carrier, CancellationToken token)
    {
        try
        {
            var read = await carrier.Input.ReadAsync(token);
            var closed = read.Buffer.IsEmpty && (read.IsCompleted || read.IsCanceled);
            carrier.Input.AdvanceTo(read.Buffer.End);
            if (!closed) throw new InvalidDataException("Unexpected data after peer exit.");
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException) { }
        token.ThrowIfCancellationRequested();
    }

    private static void CheckFlush(FlushResult flush)
    {
        if (flush.IsCanceled || flush.IsCompleted) throw new InvalidDataException("Premature flush termination.");
    }
}
