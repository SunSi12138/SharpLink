using System.Net.Security;
using SharpLink.Testing;

namespace SharpLink.IntegrationTests;

public sealed class TlsSingleFrameIntegrationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments("success", 16)]
    [Arguments("success", 4096 - ProtocolV2Constants.HeaderBytes)]
    [Arguments("failure", 16384)]
    [Arguments("cancel", 65536)]
    public async Task SingleFrameKeepsItsWriterUntilTheTlsWriteEnds(string outcome, int payloadBytes)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            return;

        using var timeout = new CancellationTokenSource(Limit);
        var token = timeout.Token;
        using var context = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        using var certificates = new Tls13TestCertificates();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        await connect;
        await using var peer = new SslStream(server.GetStream());
        var stream = new GatedSslStream(client.GetStream(), outcome == "failure");
        var connection = CreateTls(stream, certificates.ClientOptions(null), null, Limit,
            client.Client.LocalEndPoint, client.Client.RemoteEndPoint);
        await using var session = new RpcSession(connection, new RpcSessionCreationOptions(RpcSessionRole.Client, context));
        await Task.WhenAll(connection.AuthenticateAsync(token).AsTask(),
            peer.AuthenticateAsServerAsync(certificates.ServerOptions(false), token));
        if (!session.TryCompleteHandshake(new NegotiatedSessionOptions(ProtocolV2Constants.MinorVersion,
            ProtocolV2Capabilities.None, context.Protocol.MaxFramePayloadBytes,
            context.FlowControl.StreamReceiveWindowBytes, context.FlowControl.ConnectionReceiveWindowBytes)))
            throw new InvalidOperationException("The session did not accept the handshake.");

        IRpcByteBufferWriter writer = new PooledByteBufferWriter();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.None, 1))
        {
            writer.GetSpan(payloadBytes)[..payloadBytes].Fill(42);
            writer.Advance(payloadBytes);
        }
        var prepared = session.PrepareOutboundFrame(writer, default);
        var original = writer.WrittenMemory;
        var expected = original.ToArray();
        if (!session.TryEnqueuePreparedFrame(prepared, true, default, null, out var receipt, out var rejection))
            throw new InvalidOperationException("The frame was rejected.", rejection);
        var sent = receipt.AsTask();
        Task? stopping = null;
        try
        {
            var (memory, writeToken) = await stream.Entered.Task.WaitAsync(token);
            // Equals checks the backing object, offset and length of the plaintext.
            if (!memory.Span.SequenceEqual(expected) || memory.Equals(original) != (expected.Length >= 4096))
                throw new InvalidOperationException("SslStream received unexpected data or buffer ownership.");
            if (outcome == "cancel")
            {
                stopping = session.DisposeAsync().AsTask();
                if (!writeToken.IsCancellationRequested || stopping.IsCompleted)
                    throw new InvalidOperationException("Shutdown must cancel and join the outstanding write.");
            }
            if (sent.IsCompleted || session.QueuedSendBytes != expected.Length || !writer.WrittenMemory.Equals(original))
                throw new InvalidOperationException("The blocked write lost its receipt, credit or writer lease.");
        }
        finally
        {
            stream.Release.TrySetResult();
        }

        if (outcome == "success")
        {
            await sent.WaitAsync(token);
            var received = new byte[expected.Length];
            await peer.ReadExactlyAsync(received, token);
            if (!received.AsSpan().SequenceEqual(expected))
                throw new InvalidOperationException("The peer received a different frame.");
        }
        else
        {
            try { await sent.WaitAsync(token); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ConnectionClosed) { }
            if (!sent.IsFaulted)
                throw new InvalidOperationException("The interrupted write completed successfully.");
        }
        if (session.QueuedSendBytes != 0)
            throw new InvalidOperationException("The receipt settled before the queue credit was released.");
        VerifyReturned(writer);
        await (stopping ?? session.DisposeAsync().AsTask()).WaitAsync(token);
        if (stream.Writes != 1)
            throw new InvalidOperationException("The single frame was replayed.");
    }

    private static void VerifyReturned(IRpcByteBufferWriter writer)
    {
        try { _ = writer.WrittenCount; }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("The receipt settled before the writer was returned.");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern TlsStreamTransportConnection CreateTls(SslStream stream,
        SslClientAuthenticationOptions? client, SslServerAuthenticationOptions? server,
        TimeSpan timeout, EndPoint? localEndPoint, EndPoint? remoteEndPoint);

    private sealed class GatedSslStream(Stream inner, bool fail) : SslStream(inner)
    {
        internal readonly TaskCompletionSource<(ReadOnlyMemory<byte>, CancellationToken)> Entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Writes;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Writes);
            Entered.TrySetResult((buffer, cancellationToken));
            // Hold the plaintext even after cancellation until the test permits the write to end.
            await Release.Task.WaitAsync(Limit);
            cancellationToken.ThrowIfCancellationRequested();
            if (fail)
                throw new IOException("Injected TLS write failure.");
            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}
