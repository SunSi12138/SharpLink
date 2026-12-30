using System.Buffers.Binary;
using Lane = SharpLink.Abstractions.RpcFramePriority;

namespace SharpLink.Transport.Quic.Tests;

internal static partial class Smoke
{
    internal static async Task RunLanesAsync(CancellationToken token)
    {
        using var certs = new TestCertificates();
        await using var listener = await QuicServerTransportListener.ListenLanesAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
        var endpoint = (IPEndPoint)listener.LocalEndPoint;

        // A legacy client must never mistake envelopes for ordinary SharpLink bytes.
        await using (var legacy = new QuicClientTransportFactory(endpoint, "localhost", certs.Root))
        {
            try
            {
                await using var unexpected = await legacy.ConnectAsync(token);
                throw new InvalidDataException("Legacy ALPN accepted on the lane listener.");
            }
            catch (AuthenticationException)
            {
            }
            catch (QuicException ex) when (ex.QuicError == QuicError.TransportError && ex.TransportErrorCode == 0x178)
            {
            }
        }

        // An invalid stream marker must only reject this peer.
        var rejected = listener.ConnectionsRejected;
        await using (var invalid = await OpenRawAsync())
        await using (var first = await invalid.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token))
        {
            await first.WriteAsync(new byte[] { 3 }, token);
            while (listener.ConnectionsRejected == rejected)
                await Task.Delay(10, token);
        }

        await CaseAsync(async (session, streams) =>
        {
            var input = session.Input.AsStream(leaveOpen: true);
            var result = new byte[7];
            var read = input.ReadExactlyAsync(result, token).AsTask();
            // Submit a control update and cancellation before the opening request
            // reaches this receiver. They must still follow their dependencies.
            await streams[0].WriteAsync(Envelope(2, 2), token);
            await streams[0].WriteAsync(Envelope(5, 5), token);
            await streams[3].WriteAsync(Envelope(3, 3, 4), token);
            await streams[1].WriteAsync(Envelope(6, 6), token);
            await streams[2].WriteAsync(Envelope(1, 1), token);
            await streams[2].WriteAsync(Envelope(4, 0), token);
            await read;
            if (!result.AsSpan().SequenceEqual(new byte[] { 1, 2, 3, 4, 0, 5, 6 }))
                throw new InvalidDataException("Reassembly changed the submission order.");

            // Verify raw physical routing, vectored boundaries and the ordinary pipe
            // path all share a single outbound sequence, independent of inbound order.
            long sequence = 0;
            foreach (var priority in new[] { Lane.Request, Lane.BulkStream, Lane.Control, Lane.UnaryResponse })
            {
                var value = (byte)priority;
                ReadOnlyMemory<byte>[] pieces = [new byte[] { value }, default, new byte[] { 42 }];
                var flush = await session.WriteLaneVectoredAsync(priority, pieces, token);
                if (flush.IsCanceled || flush.IsCompleted)
                    throw new IOException("Unexpected early vectored termination.");
                await CheckEnvelopeAsync(streams[value], Envelope(++sequence, value, 42), token);
            }
            await session.WriteLaneAsync(Lane.BulkStream, new byte[] { 7 }, token);
            await CheckEnvelopeAsync(streams[3], Envelope(++sequence, 7), token);
            await SendAsync(session, 8, token);
            await CheckEnvelopeAsync(streams[2], Envelope(++sequence, 8), token);
        });

        await CaseAsync(async (session, streams) =>
        {
            await streams[0].WriteAsync(Envelope(2, 1), token);
            await streams[3].WriteAsync(Envelope(2, 2), token);
            await ExpectLaneFailureAsync<InvalidDataException>(session, token);
        });
        await CaseAsync(async (session, streams) =>
        {
            var bad = Envelope(1, 1);
            BinaryPrimitives.WriteInt32BigEndian(bad.AsSpan(8), int.MaxValue);
            await streams[1].WriteAsync(bad, token);
            await ExpectLaneFailureAsync<InvalidDataException>(session, token);
        });
        await CaseAsync(async (session, streams) =>
        {
            await streams[2].WriteAsync(Envelope(1, 1), token);
            await ReceiveAsync(session, 1, token);
            await streams[0].WriteAsync(Envelope(1, 2), token);
            await ExpectLaneFailureAsync<InvalidDataException>(session, token);
        });
        foreach (var prefixLength in new[] { 5, 12 })
        {
            await CaseAsync(async (session, streams) =>
            {
                // FIN in the header or immediately before the advertised payload.
                await streams[2].WriteAsync(Envelope(1, 1).AsMemory(0, prefixLength), token);
                streams[2].CompleteWrites();
                await ExpectLaneFailureAsync<EndOfStreamException>(session, token);
            });
        }
        await CaseAsync(async (session, _) =>
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = session.Input.ReadAsync(caller.Token);
            caller.Cancel();
            try
            {
                var result = await pending;
                session.Input.AdvanceTo(result.Buffer.End);
                if (!result.IsCanceled)
                    throw new InvalidDataException("Canceled QUIC read returned bytes.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
            }
            await VerifyTerminalAsync(session, token);
        });
        await CaseAsync(async (session, streams) =>
        {
            var read = ExpectLaneFailureAsync<QuicException>(session, token);
            streams[3].Abort(QuicAbortDirection.Write, 21);
            await read;
        });
        await CaseAsync(async (session, streams) =>
        {
            await streams[0].WriteAsync(Envelope(2, 42), token);
            await ExpectLaneFailureAsync<TimeoutException>(session, token);
        });
        await CaseAsync(async (session, streams) =>
        {
            // Keep one 64 KiB receive window stalled, far below this 16 MiB batch.
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pieces = Enumerable.Repeat<ReadOnlyMemory<byte>>(new byte[256 * 1024], 64).ToArray();
            var pending = session.WriteLaneVectoredAsync(Lane.BulkStream, pieces, caller.Token);
            await streams[3].ReadExactlyAsync(new byte[13], token);
            if (pending.IsCompleted)
                throw new InvalidDataException("Bulk submission ignored QUIC flow control.");
            caller.Cancel();
            try
            {
                await pending;
                throw new InvalidDataException("Canceled QUIC batch completed successfully.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
            }
            await VerifyTerminalAsync(session, token);
        });

        await using var factory = QuicClientTransportFactory.CreateLanes(endpoint, "localhost", certs.Root);
        await using var client = (QuicLaneConnection)await factory.ConnectAsync(token);
        await using var server = (QuicLaneConnection)await listener.AcceptAsync(token);
        await listener.DisposeAsync();
        await factory.DisposeAsync();
        await client.WriteLaneAsync(Lane.Control, new byte[] { 9 }, token);
        await ReceiveAsync(server, 9, token);
        var large = new byte[1024 * 1024];
        Random.Shared.NextBytes(large);
        var write = server.WriteLaneAsync(Lane.BulkStream, large, token);
        var actual = new byte[large.Length];
        await client.Input.AsStream(leaveOpen: true).ReadExactlyAsync(actual, token);
        await write;
        if (!large.AsSpan().SequenceEqual(actual))
            throw new InvalidDataException("Large payload changed during progressive reads.");
        await Task.WhenAll(client.DisposeAsync().AsTask(), client.DisposeAsync().AsTask());
        await server.DisposeAsync();

        await VerifyWorkloadAsync("quic-split", certs, token);
        await VerifyWorkloadAsync("quic-lanes", certs, token);

        ValueTask<QuicConnection> OpenRawAsync()
        {
            var tls = TestCertificates.ClientTls(certs.Root);
            tls.ApplicationProtocols = [new SslApplicationProtocol("sharplink-lanes-exp1")];
            return QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = endpoint,
                DefaultStreamErrorCode = 1,
                DefaultCloseErrorCode = 0,
                InitialReceiveWindowSizes = new ProbeWindow(16 << 20, 64 << 10).Create(),
                ClientAuthenticationOptions = tls
            }, token);
        }

        async Task CaseAsync(Func<QuicLaneConnection, QuicStream[], Task> exercise)
        {
            await using var raw = await OpenRawAsync();
            var streams = new List<QuicStream>();
            try
            {
                for (byte index = 0; index < 4; ++index)
                {
                    var stream = await raw.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
                    streams.Add(stream);
                    await stream.WriteAsync(new byte[] { index }, token);
                }
                await using var session = (QuicLaneConnection)await listener.AcceptAsync(token);
                await exercise(session, streams.ToArray());
            }
            finally
            {
                await Task.WhenAll(streams.Select(stream => stream.DisposeAsync().AsTask()));
            }
        }
    }

    private static byte[] Envelope(long sequence, params byte[] payload)
    {
        var bytes = new byte[12 + payload.Length];
        BinaryPrimitives.WriteInt64BigEndian(bytes, sequence);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), payload.Length);
        payload.CopyTo(bytes, 12);
        return bytes;
    }

    private static async Task CheckEnvelopeAsync(QuicStream stream, byte[] expected, CancellationToken token)
    {
        var actual = new byte[expected.Length];
        await stream.ReadExactlyAsync(actual, token);
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Incorrect QUIC lane envelope.");
    }

    private static async Task ExpectLaneFailureAsync<T>(QuicLaneConnection session, CancellationToken token)
        where T : Exception
    {
        try
        {
            var read = await session.Input.ReadAsync(token);
            session.Input.AdvanceTo(read.Buffer.End);
        }
        catch (T) when (!token.IsCancellationRequested)
        {
            await VerifyTerminalAsync(session, token);
            return;
        }
        throw new InvalidDataException($"Expected {typeof(T).Name} on QUIC lane failure.");
    }

    private static async Task VerifyTerminalAsync(QuicLaneConnection session, CancellationToken token)
    {
        try
        {
            await session.WriteLaneAsync(Lane.Control, new byte[] { 1 }, token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return;
        }
        throw new InvalidDataException("A failed session admitted another write.");
    }
}
