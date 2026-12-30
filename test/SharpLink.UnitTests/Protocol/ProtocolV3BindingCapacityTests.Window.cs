using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;
using static SharpLink.Testing.BindingCapacityFixture;

namespace SharpLink.UnitTests.Protocol;

public sealed partial class ProtocolV3BindingCapacityTests
{
    [Test]
    [Arguments("ordered")]
    [Arguments("serial")]
    [Arguments("serial-prefix-binding")]
    [Arguments("serial-prefix-route")]
    [Arguments("serial-binding")]
    [Arguments("serial-route")]
    [Arguments("serial-reuse")]
    [Arguments("operation")]
    [Arguments("contract")]
    [Arguments("hash")]
    [Arguments("authority")]
    [Arguments("method")]
    [Arguments("duplicate")]
    [Arguments("binding-slot")]
    [Arguments("route-slot")]
    [Arguments("prefix-binding")]
    [Arguments("prefix-route")]
    [Arguments("batch-binding")]
    [Arguments("batch-route")]
    [Arguments("tail-binding")]
    [Arguments("tail-route")]
    [Arguments("timeout-window")]
    [Arguments("timeout-serial")]
    [Arguments("timeout-handshake")]
    [Arguments("retire")]
    [Arguments("cancel")]
    public async Task TcpBootstrapBindsUseBoundedOrderedWindowsBeforeReady(string mode)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        const int header = ProtocolV3Constants.HeaderBytes;
        var manifest = new BindingManifest(mode switch
        {
            "ordered" => 128,
            "serial-prefix-binding" or "serial-prefix-route" => 8,
            "serial-binding" or "serial-route" or "serial-reuse" => 9,
            "batch-binding" or "batch-route" => 23, // two full windows
            "tail-binding" or "tail-route" => 16, // a full window, then a single Bind
            _ => 15
        });
        var serial = mode.StartsWith("serial", StringComparison.Ordinal) || mode == "timeout-serial";
        var clock = mode.StartsWith("timeout-", StringComparison.Ordinal) ? new ManualTimeProvider() : null;
        var source = new FixedGeneratedManifestSource([manifest]);
        var host = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(source).UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)host.Transport!.LocalEndPoint!).Port;
        await using var server = host.Build();
        await server.StartAsync(ct);
        using var relay = new TcpListener(IPAddress.Loopback, 0);
        relay.Start();
        var builder = SharpLinkClientBuilder.Create().UseGeneratedManifestSource(source)
            .UseRequestTimeout().UseTcp("127.0.0.1", ((IPEndPoint)relay.LocalEndpoint).Port);
        if (clock is not null)
            builder.UseTimeProvider(clock);
        if (mode == "timeout-handshake")
            builder.UseProtocol(options => options.HandshakeTimeout = TimeSpan.FromSeconds(3));
        await using var client = (SharpLinkClient)builder.Build();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connect = client.ConnectAsync(caller.Token).AsTask();
        try
        {
            using var downstream = await relay.AcceptTcpClientAsync(ct);
            using var upstream = new TcpClient { NoDelay = true };
            downstream.NoDelay = true;
            await upstream.ConnectAsync(IPAddress.Loopback, port, ct);
            var dialer = downstream.GetStream();
            var listener = upstream.GetStream();
            await listener.WriteAsync(await Read(dialer, ProtocolV2FrameType.HandshakeRequest), ct);
            var accepted = await Read(listener, ProtocolV2FrameType.HandshakeResponse);
            var capabilities = BinaryPrimitives.ReadUInt64LittleEndian(accepted.AsSpan(header + 2));
            var bit = (ulong)ProtocolV2Capabilities.BootstrapBindWindow;
            Ensure((capabilities & bit) != 0, "both real TCP endpoints offer the optional window");
            _ = ProtocolV2PayloadCodec.ReadHandshakeResponse(new(accepted.AsMemory(header)),
                new SharpLinkProtocolOptions(), out var grants);
            Ensure(grants.Length == 7, "the handshake contains the expected prefix");
            if (serial)
                BinaryPrimitives.WriteUInt64LittleEndian(accepted.AsSpan(header + 2), capabilities & ~bit);
            await dialer.WriteAsync(accepted, ct);
            await dialer.WriteAsync(await Read(listener, ProtocolV2FrameType.ContractManifest), ct);

            // Seven single-method grants fit the 1 KiB bootstrap allowance.
            // Withhold every receipt until the whole window has crossed TCP.
            // No sleeps, RTT estimate or transport-specific packet grouping.
            var total = manifest.Contracts.Count - 7;
            var width = serial ? 1 : 8;
            var corrupt = mode switch
            {
                "ordered" or "serial" or "retire" or "serial-reuse" => 0,
                "serial-prefix-binding" or "serial-prefix-route" => 1,
                "batch-binding" or "batch-route" or "tail-binding" or "tail-route" => 9,
                _ => 2
            };
            byte[]? previous = null;
            var rounds = 0;
            for (var first = 1; first <= total; first += width)
            {
                rounds++;
                var count = Math.Min(width, total - first + 1);
                for (var i = 0; i < count; i++)
                {
                    var frame = await Read(dialer, ContractBindingWire.Bind);
                    Ensure(BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(8)) == (ulong)(first + i),
                        "Bind IDs follow physical write order");
                    await listener.WriteAsync(frame, ct);
                }
                Ensure(client.ReadyConnectionCount == 0 && !connect.IsCompleted, "no early Ready publication");
                // The same reader must still dispatch control before BindAck.
                // A speculative next Bind at this point would precede Pong.
                if (first == 1)
                {
                    var ping = new byte[header + sizeof(long)];
                    ping[0] = ProtocolV3Constants.Magic;
                    ping[1] = (byte)ProtocolV2FrameType.Ping;
                    ping[4] = sizeof(long);
                    ping[header] = 7;
                    await dialer.WriteAsync(ping, ct);
                    var pong = await Read(dialer, ProtocolV2FrameType.Pong);
                    Ensure(pong[header] == 7, "the window has not blocked the bootstrap reader");
                }
                if (clock is not null)
                {
                    var outer = mode == "timeout-handshake";
                    var due = outer ? TimeSpan.FromSeconds(3) : RpcSession.ContractBindingTimeout;
                    Ensure(clock.HasActiveTimerAt(due.Ticks), "the operation deadline is armed");
                    clock.Advance(due);
                    try { await connect.WaitAsync(ct); }
                    catch (SharpLinkException error) when (error.Code ==
                        (outer ? SharpLinkErrorCode.Unavailable : SharpLinkErrorCode.ConnectionClosed))
                    {
                        Ensure(connect.IsFaulted && !caller.IsCancellationRequested && client.ReadyConnectionCount == 0,
                            "an internal deadline faults the dial without reporting caller cancellation");
                        return;
                    }
                    throw new InvalidOperationException("An unfinished Bind ignored its deadline.");
                }
                if (mode == "cancel")
                {
                    caller.Cancel();
                    try { await connect.WaitAsync(ct); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await client.StopAsync(ct);
                        Ensure(client.ReadyConnectionCount == 0, "stopping an outstanding window cannot publish");
                        return;
                    }
                    throw new InvalidOperationException("An unfinished window ignored caller cancellation.");
                }

                for (var i = 0; i < count; i++)
                {
                    var receipt = await Read(listener, ContractBindingWire.BindAck);
                    if (i == 0 && mode == "retire")
                    {
                        var retire = new byte[header + sizeof(long)];
                        retire[0] = ProtocolV3Constants.Magic;
                        retire[1] = (byte)ContractBindingWire.Invalidated;
                        retire[4] = sizeof(long);
                        receipt.AsSpan(header + 80, sizeof(long)).CopyTo(retire.AsSpan(header));
                        await dialer.WriteAsync(retire, ct);
                    }
                    if (first == 2 && mode == "serial-reuse")
                    {
                        // A later incarnation retires its predecessor even if
                        // the corresponding Invalidated notice is delayed.
                        var old = ContractBindingWire.ReadAck(new(previous!.AsMemory(header)));
                        var token = ContractBindingWire.BindingId(ContractBindingWire.SlotIndex(old.BindingId),
                            ContractBindingWire.Incarnation(old.BindingId) + 1);
                        var id = old.Routes![0].RouteId;
                        BinaryPrimitives.WriteInt64LittleEndian(receipt.AsSpan(header + 80), token);
                        BinaryPrimitives.WriteUInt64LittleEndian(receipt.AsSpan(header + ContractBindingWire.AckBytes + 8),
                            RpcRouteId.Pack(id.SlotIndex, id.Generation + 1).RawValue);
                    }
                    if (first + i == 8 && mode == "batch-route")
                        BinaryPrimitives.WriteUInt64LittleEndian(receipt.AsSpan(header + ContractBindingWire.AckBytes + 8),
                            RpcRouteId.Pack(RpcRouteId.MaxSlotIndex, 1).RawValue);
                    if (first + i == corrupt)
                    {
                        switch (mode)
                        {
                            case "operation": receipt[8]++; break;
                            case "contract": receipt[header + 8] ^= 0x40; break;
                            case "hash": receipt[header + 16] ^= 1; break;
                            case "authority": receipt[header + 32] ^= 1; break;
                            case "method": receipt[header + ContractBindingWire.AckBytes] ^= 2; break;
                            case "duplicate": receipt = previous!; break;
                            case "prefix-binding" or "serial-prefix-binding":
                                BinaryPrimitives.WriteInt64LittleEndian(receipt.AsSpan(header + 80), grants[0].BindingId);
                                break;
                            case "prefix-route" or "serial-prefix-route":
                                BinaryPrimitives.WriteUInt64LittleEndian(receipt.AsSpan(header + ContractBindingWire.AckBytes + 8),
                                    grants[0].Routes![0].RouteId.RawValue);
                                break;
                            case "binding-slot" or "batch-binding" or "tail-binding" or "serial-binding":
                                CopySlot(80);
                                break;
                            case "route-slot" or "batch-route" or "tail-route" or "serial-route":
                                CopySlot(ContractBindingWire.AckBytes + 8);
                                break;
                        }
                        await dialer.WriteAsync(receipt, ct);
                        if (mode is "binding-slot" or "route-slot" or "prefix-binding" or "prefix-route" or
                            "batch-binding" or "batch-route")
                            for (var j = i + 1; j < count; j++)
                                await dialer.WriteAsync(await Read(listener, ContractBindingWire.BindAck), ct);
                        try { await connect.WaitAsync(ct); }
                        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation)
                        {
                            Ensure(client.ReadyConnectionCount == 0, "a malformed receipt cannot publish");
                            return;
                        }
                        throw new InvalidOperationException("A malformed receipt was accepted.");

                        void CopySlot(int offset) => previous!.AsSpan(header + offset, sizeof(long))
                            .CopyTo(receipt.AsSpan(header + offset));
                    }
                    await dialer.WriteAsync(receipt, ct);
                    previous = receipt;
                }
            }
            await connect.WaitAsync(ct);
            var session = ReadySession(client);
            var retired = mode is "retire" or "serial-reuse";
            Ensure(rounds == (mode == "ordered" ? 16 : serial ? total : 1) &&
                session.PreparedBindingCount == manifest.Contracts.Count - (retired ? 1 : 0) &&
                session.ContractBindOperationForDiagnostics == (ulong)total &&
                ((session.NegotiatedCapabilities & ProtocolV2Capabilities.BootstrapBindWindow) != 0) ==
                    !serial, "all overflow receipts belong to the same session");
            foreach (var item in manifest.Contracts)
                Ensure(session.TryCaptureHandshakeRoute(item.ContractId, manifest.RpcAssemblyHash, out _) ==
                       (!retired || item.ContractId != 8), "only live grants survive bootstrap");
        }
        finally
        {
            await caller.CancelAsync();
            await connect.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task<byte[]> Read(NetworkStream stream, ProtocolV2FrameType type)
        {
            var prefix = new byte[header];
            await stream.ReadExactlyAsync(prefix, ct);
            var length = BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(4));
            Ensure(prefix[0] == ProtocolV3Constants.Magic && prefix[1] == (byte)type &&
                length is >= 0 and <= SharpLinkProtocolOptions.DefaultMaxFramePayloadBytes, $"expected {type}");
            var frame = new byte[header + length];
            prefix.CopyTo(frame, 0);
            await stream.ReadExactlyAsync(frame.AsMemory(header), ct);
            return frame;
        }
    }
}
