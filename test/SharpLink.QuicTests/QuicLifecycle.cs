using System.Diagnostics;
using System.Threading.Channels;

namespace SharpLink.Transport.Quic.Tests;

internal static partial class Smoke
{
    private enum OpenInterruption { Caller, Deadline, Shutdown, CallerDuringHandoff, ShutdownDuringHandoff }

    private static async Task VerifyNativeOpenAsync(TestCertificates certs, CancellationToken token)
    {
        foreach (var mode in Enum.GetValues<OpenInterruption>())
        {
            Progress($"VerifyNativeOpenAsync.{mode}");
            await using var listener = await QuicServerTransportListener.ListenAsync(
                new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token, new() { SessionsPerConnection = 1 });
            var openTimeout = TimeSpan.FromSeconds(mode == OpenInterruption.Deadline ? 3 : 20);
            await using var pool = new QuicClientTransportFactory((IPEndPoint)listener.LocalEndPoint, "localhost",
                new()
                {
                    PrivateRoot = certs.Root,
                    SessionsPerConnection = 2,
                    OpenTimeout = openTimeout
                });
            await using var first = await pool.ConnectAsync(token);
            await SendAsync(first, 1, token);
            await using var remote = await listener.AcceptAsync(token);
            await ReceiveAsync(remote, 1, token);

            // The local permit and slot gate are available. Only the peer's stream limit blocks this open.
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var started = Stopwatch.GetTimestamp();
            var waiting = pool.ConnectAsync(caller.Token).AsTask();
            if (waiting.IsCompleted || pool.AvailableSessions != 0)
                throw new InvalidDataException("Expected a native stream open holding the second permit.");

            if (mode is OpenInterruption.CallerDuringHandoff or OpenInterruption.ShutdownDuringHandoff)
            {
                await CancelDuringHandoffAsync(mode == OpenInterruption.ShutdownDuringHandoff);
            }
            else
            {
                if (mode == OpenInterruption.Caller)
                    await caller.CancelAsync();
                if (mode == OpenInterruption.Shutdown)
                    await Task.WhenAll(pool.DisposeAsync().AsTask(), pool.DisposeAsync().AsTask())
                        .WaitAsync(TimeSpan.FromSeconds(8), token);
                // In deadline mode only the pool's OpenTimeout can cancel the pending open.
                await ExpectCancelledAsync();
                if (mode == OpenInterruption.Deadline)
                {
                    var elapsed = Stopwatch.GetElapsedTime(started);
                    // CancelAfter uses the system timer. Allow two coarse Windows ticks (2 × 15.625 ms).
                    if (caller.IsCancellationRequested || pool.Stopping.IsCancellationRequested ||
                        elapsed < openTimeout - TimeSpan.FromMilliseconds(32))
                        throw new InvalidDataException($"Expected only the {openTimeout} open deadline to cancel, elapsed {elapsed}.");
                }
                if (pool.AvailableSessions != 1)
                    throw new InvalidDataException("The cancelled open leaked a local permit.");
                await SendAsync(remote, 2, token);
                await ReceiveAsync(first, 2, token);
                await SendAsync(first, 3, token);
                await ReceiveAsync(remote, 3, token);
                await first.DisposeAsync();
            }
            if (pool.StreamsOpened != 1 || pool.ConnectionsOpened != 1)
                throw new InvalidDataException("The cancelled open changed the pool topology.");
            if (pool.AvailableSessions != 2)
                throw new InvalidDataException("The pool did not recover both permits.");

            async Task ExpectCancelledAsync()
            {
                try
                {
                    await using var unexpected = await waiting.WaitAsync(TimeSpan.FromSeconds(8), token);
                    throw new InvalidDataException("Cancelled native open handed off a stream.");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }

            async Task CancelDuringHandoffAsync(bool shutdown)
            {
                // Run before the linked-token callback. While the original source already reports
                // cancellation, return native stream credit and make the final handoff check run.
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var release = new ManualResetEventSlim();
                using var registration = (shutdown ? pool.Stopping : caller.Token).Register(() =>
                {
                    entered.TrySetResult();
                    if (!release.Wait(TimeSpan.FromSeconds(15)))
                        throw new TimeoutException("The cancellation callback was not released.");
                });
                var stopping = shutdown ? pool.DisposeAsync().AsTask() : caller.CancelAsync();
                try
                {
                    await entered.Task.WaitAsync(token);
                    await Task.WhenAll(first.DisposeAsync().AsTask(), remote.DisposeAsync().AsTask()).WaitAsync(token);
                    await ExpectCancelledAsync();
                }
                finally
                {
                    release.Set();
                    await stopping.WaitAsync(token);
                }
            }
        }
    }

    private static async Task VerifyFullQueueShutdownAsync(TestCertificates certs, CancellationToken token)
    {
        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token, new() { PendingSessions = 1 });
        var blocked = Channel.CreateBounded<SharedConnection>(1);
        listener.ReadyWriterBlocked = blocked.Writer;
        await using var peer = await ConnectPeerAsync(listener, certs, token);
        await using var held = await peer.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
        await held.WriteAsync(new byte[] { 1 }, token);
        await using var remote = await listener.AcceptAsync(token);
        await ReceiveAsync(remote, 1, token);

        await using var queued = await peer.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
        await queued.WriteAsync(new byte[] { 2 }, token);
        await using var waiting = await peer.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
        await waiting.WriteAsync(new byte[] { 3 }, token);
        var parent = await blocked.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(8), token);
        if (parent.SessionCount != 2 || listener.AvailablePendingSessions != 0)
            throw new InvalidDataException("A blocked stream acquired a session lease.");
        await Task.WhenAll(listener.DisposeAsync().AsTask(), listener.DisposeAsync().AsTask()).WaitAsync(token);

        // The delivered stream keeps the parent alive. Connection teardown cannot mask a leaked handoff.
        var buffer = new byte[1];
        if (await queued.ReadAsync(buffer, token) != 0 || await waiting.ReadAsync(buffer, token) != 0)
            throw new InvalidDataException("An unclaimed stream was not closed during shutdown.");
        await held.WriteAsync(new byte[] { 4 }, token);
        await ReceiveAsync(remote, 4, token);
        await SendAsync(remote, 5, token);
        if (await held.ReadAsync(buffer, token) != 1 || buffer[0] != 5)
            throw new InvalidDataException("Listener shutdown interrupted a delivered stream.");
        var close = peer.AcceptInboundStreamAsync(token).AsTask();
        await remote.DisposeAsync();
        await ExpectServerCloseAsync(close, token);
    }

    private static async Task VerifySharedQueueBudgetAsync(TestCertificates certs, CancellationToken token)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
        guard.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, ct, new() { ListenConnections = 2, PendingSessions = 1 });
        var blocked = Channel.CreateBounded<SharedConnection>(2);
        listener.ReadyWriterBlocked = blocked.Writer;
        await using var left = await ConnectPeerAsync(listener, certs, ct);
        await using var first = await left.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct);
        await first.WriteAsync(new byte[] { 1 }, ct);
        await using var remoteLeft = await listener.AcceptAsync(ct);
        await ReceiveAsync(remoteLeft, 1, ct);

        // The first parent is idle after its handoff. It must leave the only slot for the second.
        await using var right = await ConnectPeerAsync(listener, certs, ct);
        await using var second = await right.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct);
        await second.WriteAsync(new byte[] { 2 }, ct);
        await using var remoteRight = await listener.AcceptAsync(ct);
        await ReceiveAsync(remoteRight, 2, ct);

        await using var queued = await left.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct);
        await queued.WriteAsync(new byte[] { 3 }, ct);
        if (!await listener.WaitForReadyAsync(ct))
            throw new InvalidDataException("The handoff queue closed unexpectedly.");
        await using var nextLeft = await left.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct);
        await using var nextRight = await right.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct);
        await nextLeft.WriteAsync(new byte[] { 4 }, ct);
        await nextRight.WriteAsync(new byte[] { 5 }, ct);
        var parent1 = await blocked.Reader.ReadAsync(ct);
        var parent2 = await blocked.Reader.ReadAsync(ct);
        if (parent1.Id == parent2.Id || parent1.SessionCount + parent2.SessionCount != 3 ||
            listener.AvailablePendingSessions != 0)
            throw new InvalidDataException("Blocked parents exceeded the shared pending session budget.");

        await using var delivered = await listener.AcceptAsync(ct);
        await ReceiveAsync(delivered, 3, ct);
        if (!await listener.WaitForReadyAsync(ct) || parent1.SessionCount + parent2.SessionCount != 4 ||
            listener.AvailablePendingSessions != 0)
            throw new InvalidDataException("One handoff must admit exactly one waiting session.");
        await listener.DisposeAsync().AsTask().WaitAsync(ct);
        var buffer = new byte[1];
        if (listener.AvailablePendingSessions != 1 || await nextLeft.ReadAsync(buffer, ct) != 0 ||
            await nextRight.ReadAsync(buffer, ct) != 0)
            throw new InvalidDataException("Shutdown leaked a pending slot or an unclaimed stream.");
        await first.WriteAsync(new byte[] { 6 }, ct);
        await ReceiveAsync(remoteLeft, 6, ct);
        await SendAsync(remoteRight, 7, ct);
        if (await second.ReadAsync(buffer, ct) != 1 || buffer[0] != 7)
            throw new InvalidDataException("Shutdown interrupted a delivered sibling.");
    }
}
