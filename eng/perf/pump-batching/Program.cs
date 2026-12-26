using System;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

// Installed only in disposable benchmark snapshots by run.sh.
public static class Program
{
    public static async Task Main(string[] args)
    {
        var profile = Enum.Parse<SharpLinkPerformanceProfile>(args[0]);
        var burst = int.Parse(args[1], CultureInfo.InvariantCulture);
        var payloadSize = int.Parse(args[2], CultureInfo.InvariantCulture);
        var samples = int.Parse(args[3], CultureInfo.InvariantCulture);
        if (!Enum.IsDefined(profile) || burst <= 0 || payloadSize < 0 || samples <= 0 || samples % burst != 0)
            throw new ArgumentException("Invalid batch probe configuration.");

        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.PerformanceProfile = profile)
            .Build(includeGeneratedAssemblyCatalog: false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var server = await listener.AcceptTcpClientAsync();
        // Match SharpLink's default socket policy for small writes on both ends.
        server.NoDelay = true;
        listener.Stop();
        await using var peer = Open(client);
        await using var session = new RpcSession(Open(server), new RpcSessionCreationOptions(RpcSessionRole.Server, context));
        if (!session.TryCompleteHandshake(new NegotiatedSessionOptions(
                ProtocolV2Constants.MinorVersion, ProtocolV2Capabilities.None,
                context.Protocol.MaxFramePayloadBytes, context.FlowControl.StreamReceiveWindowBytes,
                context.FlowControl.ConnectionReceiveWindowBytes)))
            throw new InvalidOperationException("Probe handshake failed.");

        // Exactly one sending pump in this process. Its meter fires after Advance
        // for every nonempty batch. Empty barriers have no byte measurement.
        long batches = 0, bytes = 0, singles = 0;
        var frameBytes = checked(ProtocolV2Constants.HeaderBytes + payloadSize);
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, sink) =>
        {
            if (instrument.Meter == SharpLinkTelemetry.Meter && instrument.Name == "sharplink.transport.bytes.sent")
                sink.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, value, _, _) =>
        {
            batches++;
            bytes += value;
            if (value == frameBytes)
                singles++;
        });
        meter.Start();

        using var process = Process.GetCurrentProcess();
        var payload = new byte[payloadSize];
        var warmup = await Measure(Math.Max(1, samples / burst / 4) * burst);
        var steady = await Measure(samples);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            senderNoDelay = server.NoDelay, receiverNoDelay = client.NoDelay,
            profile = profile.ToString(), burst, frameBytes, runtime = Environment.Version.ToString(),
            logicalProcessors = Environment.ProcessorCount, tickHz = Stopwatch.Frequency, warmup, steady
        }));

        async Task<object> Measure(int frames)
        {
            batches = bytes = singles = 0;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var begin = Stopwatch.GetTimestamp();
            var receive = Receive(frames, timeout.Token);
            try
            {
                for (var i = 0; i < frames; i++)
                {
                    var writer = context.Buffers.Rent();
                    try
                    {
                        using (writer.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, (ulong)i + 1))
                            writer.Write(payload);
                    }
                    catch
                    {
                        context.Buffers.Return(writer);
                        throw;
                    }
                    session.SendPacket(writer);
                    if ((i + 1) % burst == 0)
                        await session.FlushSendQueueAsync(timeout.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                timeout.Cancel();
                await ((Task)receive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
            var (reads, partialReads) = await receive.ConfigureAwait(false);
            var elapsedTicks = Stopwatch.GetTimestamp() - begin;
            process.Refresh();
            var cpuTicks = (process.TotalProcessorTime - cpu).Ticks;
            if (!session.CanAcceptCalls || session.QueuedSendBytes != 0 || bytes != (long)frames * frameBytes ||
                batches < frames / burst || batches > frames ||
                (profile == SharpLinkPerformanceProfile.LowLatency && batches != frames))
                throw new InvalidOperationException("Batch count, byte total or session drain mismatch.");
            return new
            {
                frames, batches, singles, bytes, reads, partialReads, elapsedTicks, cpuTicks,
                framesPerBatch = (double)frames / batches, framesPerRead = (double)frames / reads,
                cpuUsPerFrame = cpuTicks / (10d * frames), framesPerSecond = frames * (double)Stopwatch.Frequency / elapsedTicks
            };
        }

        async Task<(int Reads, int PartialReads)> Receive(int frames, CancellationToken token)
        {
            var count = 0;
            var reads = 0;
            var partialReads = 0;
            while (count < frames)
            {
                var read = await peer.Input.ReadAsync(token).ConfigureAwait(false);
                var buffer = read.Buffer;
                try
                {
                    reads++;
                    while (ProtocolV2FrameParser.TryReadFrame(ref buffer, context.Protocol, out var header, out var data))
                    {
                        count++;
                        if (header.Type != ProtocolV2FrameType.Response || header.RequestId != (ulong)count ||
                            data.Length != payloadSize || count > frames)
                            throw new InvalidOperationException("Unexpected frame, order or length.");
                    }
                    if (!buffer.IsEmpty)
                        partialReads++;
                    if (read.IsCompleted || read.IsCanceled || (count == frames && !buffer.IsEmpty))
                        throw new InvalidOperationException("Unexpected end or trailing bytes.");
                }
                finally
                {
                    peer.Input.AdvanceTo(buffer.Start, buffer.End);
                }
            }
            return (reads, partialReads);
        }
    }

    private static StreamTransportConnection Open(TcpClient client)
        => new(client.GetStream(), client.Client.LocalEndPoint, client.Client.RemoteEndPoint);
}
