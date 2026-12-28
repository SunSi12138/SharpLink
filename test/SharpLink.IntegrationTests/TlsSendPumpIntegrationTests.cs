using System.Diagnostics.Metrics;
using System.Net.Security;
using SharpLink.Testing;

namespace SharpLink.IntegrationTests;

public sealed class TlsSendPumpIntegrationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private const int FrameBytes = ProtocolV2Constants.HeaderBytes + ProtocolV2Constants.RequestPrefixBytes;
    private const int BatchBytes = 3 * FrameBytes;
    private const int QueueBytes = 1024;

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task ReadyFramesShareOneTlsWriteAndRetainCreditUntilCompletion(bool failWrite)
        => WithConnectionAsync("balanced", async (session, _, wire, peer, token) =>
        {
            long measuredBytes = 0;
            using var meter = new MeterListener();
            meter.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name == "sharplink.transport.bytes.sent")
                    listener.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref measuredBytes, value));
            meter.Start();

            var first = new CopyGateFrame();
            try
            {
                session.SendPacket(Frame(1, writer: first));
                await first.Entered.Task.WaitAsync(token);
                var sibling = Frame(2, ProtocolV2FrameType.Request);
                var prepared = session.PrepareOutboundFrame(sibling, default);
                if (!session.TryEnqueuePreparedFrame(prepared, true, default, null, out var receipt, out var rejection))
                    throw new InvalidOperationException("The sibling must be accepted.", rejection);
                var emitted = receipt.AsTask();
                session.SendPacket(Frame(3));
                var fence = session.FlushSendQueueAsync().AsTask();
                var deferred = Frame(4, size: QueueBytes);
                var waiting = session.SendPacketWithBackpressureAsync(deferred).AsTask();
                wire.FailWrite = failWrite;
                first.Release.TrySetResult();

                // The real SslStream has encrypted the combined plaintext. Its
                // network write is still outstanding, so all credits remain held.
                await wire.Entered.Task.WaitAsync(token);
                Check(wire.PlaintextWrites is [BatchBytes] && measuredBytes == BatchBytes,
                    "Expected one measured plaintext batch and one SslStream write.");
                Check(first.Returns == 0 && sibling.WrittenCount == FrameBytes &&
                    session.QueuedSendBytes == BatchBytes && !emitted.IsCompleted &&
                    !fence.IsCompleted && !waiting.IsCompleted, "Premature release during the encrypted write.");

                wire.Release.TrySetResult();
                var completion = Task.WhenAll(emitted, fence, waiting);
                if (failWrite)
                {
                    try { await completion.WaitAsync(token); }
                    catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ConnectionClosed) { }
                    Check(emitted.IsFaulted && fence.IsFaulted && waiting.IsFaulted &&
                        session.PublishedFailure is not null, "The failed batch must reject all three waiters.");
                    await session.DisposeAsync().AsTask().WaitAsync(token);
                    Check(wire.PlaintextWrites.Count == 1, "The failed batch was replayed.");
                }
                else
                {
                    await completion.WaitAsync(token);
                    await session.FlushSendQueueAsync(token);
                    await VerifyFramesAsync(peer, [1, 2, 3, 4], token, lastSize: QueueBytes);
                    Check(wire.PlaintextWrites is [BatchBytes, QueueBytes] &&
                        measuredBytes == BatchBytes + QueueBytes, "The deferred frame must follow the fence.");
                }
                Check(first.Returns == 1 && session.QueuedSendBytes == 0,
                    "The original owner and all reservations must settle once.");
                VerifyReturned(sibling);
                VerifyReturned(deferred);
            }
            finally
            {
                first.Release.TrySetResult();
                wire.Release.TrySetResult();
            }
        });

    [Test]
    [NotInParallel]
    [Arguments("plain")]
    [Arguments("low-latency")]
    [Arguments("throughput")]
    [Arguments("explicit")]
    [Arguments("policy-change")]
    [Arguments("stop")]
    [Arguments("forced-head")]
    [Arguments("forced-tail")]
    [Arguments("fence")]
    [Arguments("progress")]
    [Arguments("control")]
    [Arguments("limit")]
    public Task LateArrivalsRespectFlushBoundariesAndProgressPriority(string scenario)
        => WithConnectionAsync(scenario, async (session, options, wire, peer, token) =>
        {
            var first = new CopyGateFrame();
            try
            {
                var head = session.SendPacketAsync(Frame(1, writer: first), true, scenario == "forced-head").AsTask();
                await first.Entered.Task.WaitAsync(token);

                var marker = scenario == "fence" ? session.FlushSendQueueAsync().AsTask() : Task.CompletedTask;
                var secondType = scenario == "control" ? ProtocolV2FrameType.Cancel : ProtocolV2FrameType.Response;
                var second = session.SendPacketAsync(Frame(2, secondType), true, scenario == "forced-tail").AsTask();
                session.SendPacket(Frame(3));
                if (scenario == "progress")
                    session.SendPacket(Frame(4, ProtocolV2FrameType.Ping));
                if (scenario == "limit")
                    for (ulong id = 4; id <= 6; id++)
                        session.SendPacket(Frame(id));
                var fence = session.FlushSendQueueAsync().AsTask();
                if (scenario == "policy-change")
                    options.FlushPolicyState.Publish(16 * 1024, TimeSpan.FromSeconds(1));
                if (scenario == "stop")
                    session.BeginShutdown();

                first.Release.TrySetResult();
                await wire.Entered.Task.WaitAsync(token);
                var expected = scenario == "limit" ? 5 * FrameBytes : FrameBytes;
                Check(wire.PlaintextWrites is [var size] && size == expected && !fence.IsCompleted,
                    $"Unexpected first write or premature fence for {scenario}.");
                wire.Release.TrySetResult();
                await Task.WhenAll(head, marker, second, fence).WaitAsync(token);
                int[] expectedIds = scenario switch
                {
                    "progress" => [1, 4, 2, 3],
                    "limit" => [1, 2, 3, 4, 5, 6],
                    _ => [1, 2, 3]
                };
                await VerifyFramesAsync(peer, expectedIds, token);
                Check(first.Returns == 1 && session.QueuedSendBytes == 0, scenario);
            }
            finally
            {
                first.Release.TrySetResult();
                wire.Release.TrySetResult();
            }
        });

    private static async Task WithConnectionAsync(string scenario,
        Func<RpcSession, RpcSessionCreationOptions, GatedNetworkStream, Stream, CancellationToken, Task> test)
    {
        var plain = scenario == "plain";
        if (!plain && !OperatingSystem.IsLinux() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            return;

        using var timeout = new CancellationTokenSource(Limit);
        var token = timeout.Token;
        using var context = new SharpLinkRuntimeContextBuilder().Configure(options =>
        {
            options.FlowControl.MaxSendQueueBytes = QueueBytes;
            options.PerformanceProfile = scenario switch
            {
                "low-latency" => SharpLinkPerformanceProfile.LowLatency,
                "throughput" => SharpLinkPerformanceProfile.Throughput,
                _ => SharpLinkPerformanceProfile.Balanced
            };
        }).Build(includeGeneratedAssemblyCatalog: false);
        var creationOptions = new RpcSessionCreationOptions(RpcSessionRole.Client, context,
            scenario == "explicit" ? RpcSessionFlushOptions.Default : null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        await connect;
        using var certificates = plain ? null : new Tls13TestCertificates();
        await using var wire = new GatedNetworkStream(client.Client, plain);
        await using Stream peer = plain ? server.GetStream() : new SslStream(server.GetStream());
        StreamTransportConnection connection = plain
            ? new StreamTransportConnection(wire, client.Client.LocalEndPoint, client.Client.RemoteEndPoint)
            : CreateTls(new ObservedSslStream(wire, wire.PlaintextWrites), certificates!.ClientOptions(null), null, Limit,
                client.Client.LocalEndPoint, client.Client.RemoteEndPoint);
        await using var session = new RpcSession(connection, creationOptions);
        if (connection is TlsStreamTransportConnection tls)
            await Task.WhenAll(tls.AuthenticateAsync(token).AsTask(),
                ((SslStream)peer).AuthenticateAsServerAsync(certificates!.ServerOptions(false), token));

        Check(session.TryCompleteHandshake(new NegotiatedSessionOptions(ProtocolV2Constants.MinorVersion,
            ProtocolV2Capabilities.None, context.Protocol.MaxFramePayloadBytes,
            context.FlowControl.StreamReceiveWindowBytes, context.FlowControl.ConnectionReceiveWindowBytes)),
            "The pump requires a ready session.");
        wire.PlaintextWrites.Clear();
        wire.Armed = true;
        await test(session, creationOptions, wire, peer, token);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern TlsStreamTransportConnection CreateTls(SslStream stream,
        SslClientAuthenticationOptions? client, SslServerAuthenticationOptions? server,
        TimeSpan timeout, EndPoint? localEndPoint, EndPoint? remoteEndPoint);

    private sealed class ObservedSslStream(NetworkStream wire, List<int> writes) : SslStream(wire)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            writes.Add(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class GatedNetworkStream(Socket socket, bool plain) : NetworkStream(socket)
    {
        internal readonly List<int> PlaintextWrites = [];
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Armed;
        internal bool FailWrite;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (plain)
                PlaintextWrites.Add(buffer.Length);
            if (Armed)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(Limit, cancellationToken);
                if (FailWrite)
                    throw new IOException("Injected encrypted transport failure.");
            }
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private static IRpcByteBufferWriter Frame(ulong id, ProtocolV2FrameType type = ProtocolV2FrameType.Response,
        int size = FrameBytes, IRpcByteBufferWriter? writer = null)
    {
        writer ??= new PooledByteBufferWriter();
        using (writer.BeginPacketScope(type, ProtocolV2FrameFlags.None, id))
        {
            var bytes = size - ProtocolV2Constants.HeaderBytes;
            writer.GetSpan(bytes)[..bytes].Fill((byte)id);
            writer.Advance(bytes);
        }
        return writer;
    }

    private static async Task VerifyFramesAsync(Stream peer, int[] ids, CancellationToken token, int lastSize = FrameBytes)
    {
        for (var i = 0; i < ids.Length; i++)
        {
            var bytes = new byte[i == ids.Length - 1 ? lastSize : FrameBytes];
            await peer.ReadExactlyAsync(bytes, token);
            Check(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1)) == bytes.Length - ProtocolV2Constants.HeaderBytes &&
                BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(7)) == ids[i] &&
                !bytes.AsSpan(ProtocolV2Constants.HeaderBytes).ContainsAnyExcept((byte)ids[i]),
                "Incorrect frame order, length or payload.");
        }
    }

    // The frame is paused only when the pump reads its memory after borrowing the output span.
    private sealed class CopyGateFrame : MemoryManager<byte>, IRpcByteBufferWriter
    {
        private readonly PooledByteBufferWriter _inner = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Returns;
        public int WrittenCount => _inner.WrittenCount;
        public ReadOnlyMemory<byte> WrittenMemory => CreateMemory(WrittenCount);
        public Span<byte> WrittenSpan => _inner.WrittenSpan;
        public int Capacity => _inner.Capacity;
        public void Clear() => _inner.Clear();
        public void Advance(int count) => _inner.Advance(count);
        Memory<byte> IBufferWriter<byte>.GetMemory(int sizeHint) => _inner.GetMemory(sizeHint);
        Span<byte> IBufferWriter<byte>.GetSpan(int sizeHint) => _inner.GetSpan(sizeHint);
        public override Span<byte> GetSpan()
        {
            Entered.TrySetResult();
            Release.Task.WaitAsync(Limit).GetAwaiter().GetResult();
            return _inner.WrittenSpan;
        }
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing)
        {
            Interlocked.Increment(ref Returns);
            _inner.Dispose();
        }
    }

    private static void VerifyReturned(IRpcByteBufferWriter writer)
    {
        try { _ = writer.WrittenCount; }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("A writer lease survived the physical drain.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
