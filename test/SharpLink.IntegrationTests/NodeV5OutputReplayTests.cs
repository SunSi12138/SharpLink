namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // The real StreamPipeWriter cannot tell how much of a failed network write
    // reached the peer. Let any accidental retry succeed, including at disposal.
    private sealed class InterruptedFrameStream(Socket socket, int delivered, bool cancel)
        : NetworkStream(socket, ownsSocket: true)
    {
        internal readonly TaskCompletionSource Sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly IOException Failure = new("Injected failure after writing frame bytes.");
        internal bool Armed;
        internal int Attempts;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!Volatile.Read(ref Armed) || Interlocked.Increment(ref Attempts) != 1)
            {
                await base.WriteAsync(buffer, cancellationToken);
                return;
            }

            await base.WriteAsync(buffer[..delivered], cancellationToken);
            Sent.TrySetResult();
            if (cancel)
            {
                using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
                await Resume.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }
            throw Failure;
        }
    }

    [Test]
    [Arguments(7, false)]
    [Arguments(17, false)]
    [Arguments(7, true)]
    public async Task PeerShutdownDoesNotReplayAnInterruptedTcpWrite(int delivered, bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(listener.LocalEndpoint, ct);
        using var accepted = await listener.AcceptSocketAsync(ct);
        var stream = new InterruptedFrameStream(socket, delivered, cancel);
        await using var transport = new SocketTransportConnection(socket, stream);
        await using var node = SharpLinkNode.CreateBuilder().Dial("wire", () => new DrainPipeFactory(transport))
            .AllowAnonymous("wire").Build();
        await using var remote = new StreamTransportConnection(new NetworkStream(accepted, ownsSocket: true));
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        try
        {
            Volatile.Write(ref stream.Armed, true);
            await wire.WriteAsync(14, 1, 42, [5]);
            await stream.Sent.Task.WaitAsync(ct);
            if (cancel)
            {
                peer.Abort();
                await stream.Cancelled.Task.WaitAsync(ct);
                Check(!peer.Completion.IsCompleted && stream.CanWrite,
                    "Cancellation released the transport before the pending write settled.");
            }
        }
        finally { stream.Resume.TrySetResult(); }

        await peer.Completion.WaitAsync(ct);
        using var bytes = new MemoryStream();
        await remote.Input.AsStream(leaveOpen: true).CopyToAsync(bytes, ct);
        // Peer shutdown alone must close the socket and expose EOF. Repeated
        // disposal by the transport owner cannot add another physical write.
        Check(!stream.CanWrite, "Peer shutdown left its output stream open.");
        await transport.DisposeAsync();
        byte[] pong = [0x8B, 15, 1, 0, .. I32(1), .. I64(42), 5];
        Check(stream.Attempts == 1 && bytes.ToArray().AsSpan().SequenceEqual(pong.AsSpan(0, delivered)),
            $"Shutdown replayed a failed Pong. Writes={stream.Attempts}, sent={delivered}, received={bytes.Length}.");
        Check(peer.State == PeerSessionState.Closed && node.RegisteredSessionCount == 0,
            "A failed write left the session registered.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectedHandshakeDoesNotReplayAnInterruptedTcpWrite(bool ready)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(listener.LocalEndpoint, ct);
        using var accepted = await listener.AcceptSocketAsync(ct);
        var stream = new InterruptedFrameStream(socket, 7, false);
        await using var transport = new SocketTransportConnection(socket, stream);
        await using var node = SharpLinkNode.CreateBuilder().Dial("wire", () => new DrainPipeFactory(transport))
            .AllowAnonymous("wire").Build();
        await using var remote = new StreamTransportConnection(new NetworkStream(accepted, ownsSocket: true));
        await node.StartAsync(ct);
        Volatile.Write(ref stream.Armed, !ready);
        var opening = node.OpenSessionAsync("wire", ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(18), node.Limits.MaxPayloadBytes);
        if (ready)
        {
            var wire = new WirePeer(remote, ct);
            (await wire.ReadAsync(0, 0, 0)).End(hello);
            Volatile.Write(ref stream.Armed, true);
            await wire.WriteAsync(1, 0, 0, hello);
        }
        await ExpectAsync<IOException>(() => opening.WaitAsync(ct), error => ReferenceEquals(error, stream.Failure));
        using var bytes = new MemoryStream();
        await remote.Input.AsStream(leaveOpen: true).CopyToAsync(bytes, ct);
        // Peer shutdown alone must close the socket and expose EOF. Repeated
        // disposal by the transport owner cannot add another physical write.
        Check(!stream.CanWrite, "Peer shutdown left its output stream open.");
        await transport.DisposeAsync();
        byte[] prefix = [0x8B, (byte)(ready ? 16 : 0), 0, 0, (byte)(ready ? 6 : hello.Length), 0, 0];
        Check(stream.Attempts == 1 && bytes.ToArray().AsSpan().SequenceEqual(prefix),
            $"Handshake cleanup replayed a failed write. Writes={stream.Attempts}, received={bytes.Length}.");
        Check(node.RegisteredSessionCount == 0, "A failed handshake published a session.");
    }
}
