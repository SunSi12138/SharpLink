namespace SharpLink.Transport.Quic.Tests;

internal static partial class Smoke
{
    private sealed class HandshakeGate
    {
        internal readonly TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ValueTask<QuicListener> ListenAsync(TestCertificates certs, CancellationToken token)
            => QuicListener.ListenAsync(new QuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ListenBacklog = 4,
                ApplicationProtocols = [QuicTransport.Protocol],
                ConnectionOptionsCallback = async (_, _, cancellation) =>
                {
                    if (!First.TrySetResult())
                        Second.TrySetResult();
                    await Release.Task.WaitAsync(cancellation);
                    return new QuicServerConnectionOptions
                    {
                        DefaultCloseErrorCode = 0,
                        DefaultStreamErrorCode = QuicTransport.StreamError,
                        MaxInboundBidirectionalStreams = 1,
                        ServerAuthenticationOptions = new SslServerAuthenticationOptions
                        {
                            ServerCertificate = certs.Server,
                            ApplicationProtocols = [QuicTransport.Protocol]
                        }
                    };
                }
            }, token);
    }

    private static async Task VerifyOverlappingOpeningsAsync(TestCertificates certs, CancellationToken token)
    {
        var gate = new HandshakeGate();
        await using var listener = await gate.ListenAsync(certs, token);
        await using var pool = new QuicClientTransportFactory(listener.LocalEndPoint, "localhost", certs.Root,
            physicalConnections: 2);
        var first = pool.ConnectAsync(token).AsTask();
        Task<ITransportConnection> second;
        try
        {
            await gate.First.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            second = pool.ConnectAsync(token).AsTask();
            await gate.Second.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            gate.Release.TrySetResult();
        }

        await using var peer1 = await listener.AcceptConnectionAsync(token);
        await using var peer2 = await listener.AcceptConnectionAsync(token);
        await using var session1 = await first;
        await using var session2 = await second;
        if (pool.Openings is not [{ Dispatched: false } a, { Dispatched: true } b] ||
            a.Started <= 0 || a.Started >= b.Started || b.Started >= Math.Min(a.Finished, b.Finished))
            throw new InvalidDataException("Expected overlapping inline and dispatched QUIC handshakes.");
    }

    private static async Task VerifyQueuedHandshakeCancellationAsync(TestCertificates certs, bool stopFactory,
        CancellationToken token)
    {
        var gate = new HandshakeGate();
        await using var listener = await gate.ListenAsync(certs, token);
        // A name mismatch releases the only slot without leaving a reusable connection.
        await using var pool = new QuicClientTransportFactory(listener.LocalEndPoint, "wrong.invalid", certs.Root);
        var first = pool.ConnectAsync(token).AsTask();
        try
        {
            await gate.First.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var queued = pool.ConnectAsync(caller.Token).AsTask();
            if (queued.IsCompleted)
                throw new InvalidDataException("The first handshake should still own the slot.");

            await DuringDelayedCancellationAsync(pool, caller, stopFactory, token, async () =>
            {
                gate.Release.SetResult();
                try
                {
                    await using var unexpected = await first.WaitAsync(TimeSpan.FromSeconds(5), token);
                    throw new InvalidDataException("A mismatched peer certificate was accepted.");
                }
                catch (AuthenticationException)
                {
                }
                await ExpectCancelledAsync(new(queued.WaitAsync(TimeSpan.FromSeconds(5), token)));
                token.ThrowIfCancellationRequested();
                if (gate.Second.Task.IsCompleted || pool.Openings is not [null] || pool.ConnectionsOpened != 0)
                    throw new InvalidDataException("A cancelled slot waiter started another native handshake.");
            });
        }
        finally
        {
            gate.Release.TrySetResult();
        }
    }
}
