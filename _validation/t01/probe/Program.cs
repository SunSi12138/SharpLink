using System.Diagnostics;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using SharpLink.Runtime;

var mode = args[0];
var tokenEnabled = bool.Parse(args[1]);
var n = int.Parse(args[2]);
var warm = int.Parse(args[3]);
using var cancel = new CancellationTokenSource();
var token = tokenEnabled ? cancel.Token : default;
if (mode == "native")
{
    const int cap = 64 * 1024;
    var name = $"sharplink-t01-{Guid.NewGuid():N}";
    var options = new SharedMemoryTransportOptions { CapacityPerDirectionBytes = cap, SpinCount = 0, HandshakeTimeout = TimeSpan.FromSeconds(5) };
    await using var listener = new SharedMemoryServerTransportListener(name, options);
    await using var factory = new SharedMemoryClientTransportFactory(name, options);
    var accepting = listener.AcceptAsync().AsTask();
    await using var client = await factory.ConnectAsync();
    await using var server = await accepting;
    await Measure((SharedMemoryPipeReader)server.Input, client.Output, null, null);
}
else if (mode == "component")
{
    // Only the notification stream is stubbed. Actual mapping, reader, control, async pulse,
    // cancellation registration and pooled read state machine are the runtime under test.
    await using var mapping = SharedMemoryMapping.CreateServer(64 * 1024, RandomNumberGenerator.GetBytes(32), out _);
    await using var control = new SharedMemoryControlChannel(new SilentControlStream());
    var direction = SharedMemoryLayout.GetDirection(mapping, clientToServer: true);
    var reader = new SharedMemoryPipeReader(direction, control, spinCount: 0);
    await Measure(reader, null, direction, control);
    await reader.CompleteAsync();
}
else throw new ArgumentOutOfRangeException();

async Task Measure(SharedMemoryPipeReader reader, PipeWriter? writer, SharedMemoryRingDirection? ring, SharedMemoryControlChannel? control)
{
    await Cycle(warm);
    var bytes = GC.GetTotalAllocatedBytes(precise: true);
    var counts = await Cycle(n);
    var after = GC.GetTotalAllocatedBytes(precise: true);
    if (counts.Pending != n || counts.Consumed != n) throw new InvalidOperationException("bad census");
    Console.WriteLine(JsonSerializer.Serialize(new { mode, tokenEnabled, warm, n, pending = counts.Pending, consumed = counts.Consumed, processBytes = after - bytes, bytesPerPendingRead = (after - bytes) / (double)n, runtime = Environment.Version.ToString() }));

    async Task<(int Pending,int Consumed)> Cycle(int iterations)
    {
        var checks = 0;
        var consumed = 0;
        for (var i = 0; i < iterations; i++)
        {
            var read = reader.ReadAsync(token);
            if (read.IsCompleted) throw new InvalidOperationException("not pending");
            if (!reader.HasPendingDataWait && !SpinWait.SpinUntil(() => reader.HasPendingDataWait, TimeSpan.FromSeconds(2)))
                throw new InvalidOperationException("no actual pending pulse");
            checks++;
            var value = unchecked((byte)i);
            if (writer is not null)
            {
                writer.GetSpan(1)[0] = value;
                writer.Advance(1);
                var flush = await writer.FlushAsync();
                if (flush.IsCanceled || flush.IsCompleted) throw new EndOfStreamException();
            }
            else
            {
                long offset = ring!.ReadWritePosition();
                if (offset != ring.ReadReadPosition()) throw new InvalidOperationException("ring ownership");
                ring.Memory.Span[(int)(offset & ring.Mask)] = value;
                ring.PublishWritePosition(offset + 1);
                control!.PulseDataWaiter();
            }
            var result = await read;
            if (result.IsCanceled || result.IsCompleted || result.Buffer.Length != 1 || result.Buffer.FirstSpan[0] != value) throw new InvalidOperationException("incorrect result");
            reader.AdvanceTo(result.Buffer.End);
            consumed++;
        }
        return (checks,consumed);
    }
}
sealed class SilentControlStream() : PipeStream(PipeDirection.InOut, 1)
{
    readonly TaskCompletionSource<int> reader = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => new(reader.Task);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => ValueTask.CompletedTask;
    public override ValueTask DisposeAsync(){ reader.TrySetResult(0); return ValueTask.CompletedTask; }
}
