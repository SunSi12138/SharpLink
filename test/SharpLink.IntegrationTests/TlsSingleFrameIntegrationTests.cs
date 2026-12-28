using System.Net.Security;
using SharpLink.Testing;

namespace SharpLink.IntegrationTests;

public sealed class TlsSingleFrameIntegrationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private const int Threshold = 16 * 1024;

    public enum Scenario
    {
        Normal, MutualTls, LowLatency, Throughput, ExplicitWindow, ForceFlush, CustomWriter, Failure, Shutdown
    }

    [Test]
    [Arguments(Scenario.Normal, Threshold - 1, false)]
    [Arguments(Scenario.Normal, Threshold, true)]
    [Arguments(Scenario.MutualTls, 64 * 1024, true)]
    [Arguments(Scenario.LowLatency, Threshold, false)]
    [Arguments(Scenario.Throughput, 64 * 1024, false)]
    [Arguments(Scenario.ExplicitWindow, Threshold, false)]
    [Arguments(Scenario.ForceFlush, Threshold, false)]
    [Arguments(Scenario.CustomWriter, Threshold, false)]
    [Arguments(Scenario.Failure, Threshold, true)]
    [Arguments(Scenario.Shutdown, 64 * 1024, true)]
    public async Task SingleFrameKeepsItsWriterUntilTheTlsWriteEnds(Scenario scenario, int frameBytes, bool borrow)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            return;

        using var timeout = new CancellationTokenSource(Limit);
        var token = timeout.Token;
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.PerformanceProfile = scenario switch
            {
                Scenario.LowLatency => SharpLinkPerformanceProfile.LowLatency,
                Scenario.Throughput => SharpLinkPerformanceProfile.Throughput,
                _ => SharpLinkPerformanceProfile.Balanced
            })
            .Build(includeGeneratedAssemblyCatalog: false);
        using var certificates = new Tls13TestCertificates();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        await connect;
        await using var peer = new SslStream(server.GetStream());
        var mutual = scenario == Scenario.MutualTls;
        var stream = new GatedSslStream(client.GetStream(), scenario == Scenario.Failure);
        var connection = CreateTls(stream, certificates.ClientOptions(mutual ? certificates.Client : null), null, Limit,
            client.Client.LocalEndPoint, client.Client.RemoteEndPoint);
        var settings = new RpcSessionCreationOptions(RpcSessionRole.Client, context,
            scenario == Scenario.ExplicitWindow ? RpcSessionFlushOptions.Default : null);
        await using var session = new RpcSession(connection, settings);
        await Task.WhenAll(connection.AuthenticateAsync(token).AsTask(),
            peer.AuthenticateAsServerAsync(certificates.ServerOptions(mutual), token));
        if (!session.TryCompleteHandshake(new NegotiatedSessionOptions(ProtocolV2Constants.MinorVersion,
            ProtocolV2Capabilities.None, context.Protocol.MaxFramePayloadBytes,
            context.FlowControl.StreamReceiveWindowBytes, context.FlowControl.ConnectionReceiveWindowBytes)))
            throw new InvalidOperationException("The session did not accept the handshake.");

        var payloadBytes = frameBytes - ProtocolV2Constants.HeaderBytes;
        IRpcByteBufferWriter writer = scenario == Scenario.CustomWriter ? new CustomWriter() : session.RentFrameWriter();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.None, 1))
        {
            writer.GetSpan(payloadBytes)[..payloadBytes].Fill(42);
            writer.Advance(payloadBytes);
        }
        var original = writer.WrittenMemory;
        var expected = original.ToArray();
        var flushes = stream.Flushes;
        var sent = Send(session, writer, scenario == Scenario.ForceFlush).AsTask();
        Task? stopping = null;
        try
        {
            var (memory, writeToken) = await stream.Entered.Task.WaitAsync(token);
            // Equals checks the backing object, offset and length of the plaintext.
            if (!memory.Span.SequenceEqual(expected) || memory.Equals(original) != borrow)
                throw new InvalidOperationException("SslStream received unexpected data or buffer ownership.");
            if (scenario == Scenario.Shutdown)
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

        if (scenario is not (Scenario.Failure or Scenario.Shutdown))
        {
            var received = new byte[expected.Length];
            var read = peer.ReadExactlyAsync(received, token);
            await sent.WaitAsync(token);
            if (stream.Flushes != flushes + 1)
                throw new InvalidOperationException("The receipt requires a completed TLS flush.");
            await read;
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

    private static ValueTask Send(RpcSession session, IRpcByteBufferWriter writer, bool forceFlush)
    {
        if (forceFlush)
            return session.SendPacketAndFlushAsync(writer);
        var prepared = session.PrepareOutboundFrame(writer, default);
        if (!session.TryEnqueuePreparedFrame(prepared, true, default, null, out var receipt, out var rejection))
            throw new InvalidOperationException("The frame was rejected.", rejection);
        return receipt;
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

    private sealed class CustomWriter : IRpcByteBufferWriter
    {
        private readonly PooledByteBufferWriter _inner = new();
        public int WrittenCount => _inner.WrittenCount;
        public ReadOnlyMemory<byte> WrittenMemory => _inner.WrittenMemory;
        public Span<byte> WrittenSpan => _inner.WrittenSpan;
        public int Capacity => _inner.Capacity;
        public void Clear() => _inner.Clear();
        public void Advance(int count) => _inner.Advance(count);
        public Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);
        public Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);
        public void Dispose() => _inner.Dispose();
    }

    private sealed class GatedSslStream(Stream inner, bool fail) : SslStream(inner)
    {
        internal readonly TaskCompletionSource<(ReadOnlyMemory<byte>, CancellationToken)> Entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Writes;
        internal int Flushes;

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await base.FlushAsync(cancellationToken);
            Interlocked.Increment(ref Flushes);
        }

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
