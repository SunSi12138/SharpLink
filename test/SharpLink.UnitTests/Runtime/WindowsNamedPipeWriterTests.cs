using System.Buffers;
using System.IO.Pipelines;

namespace SharpLink.UnitTests.Runtime;

public class WindowsNamedPipeWriterTests
{
    [Test]
    public async Task WriterShouldGrowFlushAndCompletePendingBytes()
    {
        var pipe = new Pipe();
        await using var stream = pipe.Writer.AsStream(leaveOpen: true);
        var writer = new WindowsNamedPipeWriter(stream);
        try
        {
            var payload = new byte[20_000];
            for (var i = 0; i < payload.Length; i++)
                payload[i] = (byte)((i * 5 + 1) & 0xFF);

            payload.AsSpan().CopyTo(writer.GetSpan(payload.Length));
            writer.Advance(payload.Length);
            await Assert.That(writer.UnflushedBytes).IsEqualTo(payload.Length);

            var flush = await writer.FlushAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(flush.IsCanceled).IsFalse();
            await Assert.That(flush.IsCompleted).IsFalse();
            await Assert.That(writer.UnflushedBytes).IsEqualTo(0L);

            var tail = new byte[] { 0xAA, 0xBB, 0xCC };
            tail.AsSpan().CopyTo(writer.GetSpan(tail.Length));
            writer.Advance(tail.Length);
            await writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await pipe.Writer.CompleteAsync();

            var received = new List<byte>();
            while (true)
            {
                var read = await pipe.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                received.AddRange(read.Buffer.ToArray());
                pipe.Reader.AdvanceTo(read.Buffer.End);
                if (read.IsCompleted)
                    break;
            }

            await Assert.That(received.Count).IsEqualTo(payload.Length + tail.Length);
            await Assert.That(received.ToArray().AsSpan(0, payload.Length).SequenceEqual(payload)).IsTrue();
            await Assert.That(received.ToArray().AsSpan(payload.Length).SequenceEqual(tail)).IsTrue();
        }
        finally
        {
            await writer.CompleteAsync();
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [Test]
    public async Task WriterShouldHonorCancelPendingAndCallerToken()
    {
        var stream = new ControlledWriteStream();
        var writer = new WindowsNamedPipeWriter(stream);
        try
        {
            using var lifetime = new CancellationTokenSource();
            writer.GetSpan(4)[..4].Fill(0x42);
            writer.Advance(4);
            var pendingWrite = writer.FlushAsync(lifetime.Token).AsTask();
            await stream.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            writer.CancelPendingFlush();
            var canceledWrite = await pendingWrite.WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(canceledWrite.IsCanceled).IsTrue();

            using var callerCancel = new CancellationTokenSource();
            var tokenWrite = writer.FlushAsync(callerCancel.Token).AsTask();
            callerCancel.Cancel();
            var failed = false;
            try
            {
                await tokenWrite.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == callerCancel.Token)
            {
                failed = true;
            }
            await Assert.That(failed).IsTrue();
        }
        finally
        {
            await writer.CompleteAsync(new OperationCanceledException());
        }
    }

    private sealed class ControlledWriteStream : Stream
    {
        internal TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
    }
}
