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

    [Test]
    public async Task WriteAsyncWithPreCanceledTokenShouldNotBufferOrLeakPayload()
    {
        using var output = new MemoryStream();
        var writer = new WindowsNamedPipeWriter(output);
        try
        {
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();

            var rejectedPayload = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
            var canceledWrite = writer.WriteAsync(rejectedPayload, canceled.Token);
            await Assert.That(canceledWrite.IsCanceled).IsTrue();
            await Assert.That(writer.UnflushedBytes).IsEqualTo(0L);

            var validPayload = new byte[] { 0x11, 0x22, 0x33 };
            var flush = await writer.WriteAsync(validPayload).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(flush.IsCanceled).IsFalse();
            await Assert.That(flush.IsCompleted).IsFalse();
            await Assert.That(writer.UnflushedBytes).IsEqualTo(0L);

            await writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(output.ToArray().SequenceEqual(validPayload)).IsTrue();
        }
        finally
        {
            await writer.CompleteAsync();
        }

        // Also verify pre-canceled WriteAsync followed immediately by CompleteAsync writes empty stream.
        using var emptyOutput = new MemoryStream();
        var writer2 = new WindowsNamedPipeWriter(emptyOutput);
        try
        {
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            var canceledWrite = writer2.WriteAsync(new byte[] { 1, 2, 3, 4 }, canceled.Token);
            await Assert.That(canceledWrite.IsCanceled).IsTrue();
            await Assert.That(writer2.UnflushedBytes).IsEqualTo(0L);
            await writer2.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(emptyOutput.Length).IsEqualTo(0L);
        }
        finally
        {
            await writer2.CompleteAsync();
        }
    }

    [Test]
    public async Task SynchronousCompleteShouldFlushBufferedTailOnSuccessAndDropOnException()
    {
        using var successOutput = new MemoryStream();
        var successWriter = new WindowsNamedPipeWriter(successOutput);
        var tail = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50 };
        tail.AsSpan().CopyTo(successWriter.GetSpan(tail.Length));
        successWriter.Advance(tail.Length);
        await Assert.That(successWriter.UnflushedBytes).IsEqualTo(tail.Length);
        successWriter.Complete();
        await Assert.That(successOutput.ToArray().SequenceEqual(tail)).IsTrue();
        await successWriter.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(successWriter.RetainedBufferCapacityForTests).IsEqualTo(0);

        using var failedOutput = new MemoryStream();
        var failedWriter = new WindowsNamedPipeWriter(failedOutput);
        tail.AsSpan().CopyTo(failedWriter.GetSpan(tail.Length));
        failedWriter.Advance(tail.Length);
        failedWriter.Complete(new IOException("abort tail"));
        await failedWriter.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(failedOutput.Length).IsEqualTo(0L);
        await Assert.That(failedWriter.RetainedBufferCapacityForTests).IsEqualTo(0);
    }

    [Test]
    public async Task WriterShouldReleaseOversizedBufferAfterFlushAndStayBounded()
    {
        using var output = new MemoryStream();
        var writer = new WindowsNamedPipeWriter(output);
        try
        {
            var largePayload = new byte[1024 * 1024];
            for (var i = 0; i < largePayload.Length; i++)
                largePayload[i] = (byte)(i & 0xFF);

            var largeFlush = await writer.WriteAsync(largePayload).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(largeFlush.IsCanceled).IsFalse();
            await Assert.That(writer.UnflushedBytes).IsEqualTo(0L);
            await Assert.That(writer.RetainedBufferCapacityForTests).IsEqualTo(0);

            var smallPayload = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };
            var smallFlush = await writer.WriteAsync(smallPayload).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(smallFlush.IsCanceled).IsFalse();
            await Assert.That(writer.RetainedBufferCapacityForTests)
                .IsLessThanOrEqualTo(BufferWriterPoolOptions.MaximumRetainedCapacityBytes);

            await writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(writer.RetainedBufferCapacityForTests).IsEqualTo(0);

            var written = output.ToArray();
            await Assert.That(written.Length).IsEqualTo(largePayload.Length + smallPayload.Length);
            await Assert.That(written.AsSpan(0, largePayload.Length).SequenceEqual(largePayload)).IsTrue();
            await Assert.That(written.AsSpan(largePayload.Length).SequenceEqual(smallPayload)).IsTrue();
        }
        finally
        {
            await writer.CompleteAsync();
        }
    }

    [Test]
    public async Task CancelPendingFlushBeforeWriteAsyncShouldNotBufferOrLeakPayload()
    {
        // 1. CancelPendingFlush -> WriteAsync(A) -> WriteAsync(B): stream must receive only B.
        using (var output = new MemoryStream())
        {
            var writer = new WindowsNamedPipeWriter(output);
            try
            {
                writer.CancelPendingFlush();
                var canceled = await writer.WriteAsync(new byte[] { 0x41 }).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.That(canceled.IsCanceled).IsTrue();
                await Assert.That(writer.UnflushedBytes).IsEqualTo(0L);

                var ok = await writer.WriteAsync(new byte[] { 0x42 }).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.That(ok.IsCanceled).IsFalse();
                await writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.That(output.ToArray().SequenceEqual(new byte[] { 0x42 })).IsTrue();
            }
            finally
            {
                await writer.CompleteAsync();
            }
        }

        // 2. CancelPendingFlush -> WriteAsync(A) -> synchronous Complete(): stream must receive empty.
        using (var output = new MemoryStream())
        {
            var writer = new WindowsNamedPipeWriter(output);
            writer.CancelPendingFlush();
            var canceled = await writer.WriteAsync(new byte[] { 0x41 }).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(canceled.IsCanceled).IsTrue();
            await Assert.That(writer.UnflushedBytes).IsEqualTo(0L);
            writer.Complete();
            await writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(output.Length).IsEqualTo(0L);
        }

        // 3. CancelPendingFlush -> WriteAsync(A) -> CompleteAsync(): stream must receive empty.
        using (var output = new MemoryStream())
        {
            var writer = new WindowsNamedPipeWriter(output);
            writer.CancelPendingFlush();
            var canceled = await writer.WriteAsync(new byte[] { 0x41 }).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(canceled.IsCanceled).IsTrue();
            await writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(output.Length).IsEqualTo(0L);
        }

        // 4. Legitimate Advance(prefix) -> CancelPendingFlush -> WriteAsync(A) -> Complete():
        //    must preserve prefix and discard rejected external source A.
        using (var output = new MemoryStream())
        {
            var writer = new WindowsNamedPipeWriter(output);
            var prefix = new byte[] { 0x10, 0x20 };
            prefix.AsSpan().CopyTo(writer.GetSpan(prefix.Length));
            writer.Advance(prefix.Length);

            writer.CancelPendingFlush();
            var canceled = await writer.WriteAsync(new byte[] { 0x41 }).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(canceled.IsCanceled).IsTrue();
            await Assert.That(writer.UnflushedBytes).IsEqualTo(prefix.Length);

            writer.Complete();
            await writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(output.ToArray().SequenceEqual(prefix)).IsTrue();
        }

        // 5. Concurrent CancelPendingFlush arriving between copy and I/O submission rolls back external source A.
        using (var output = new MemoryStream())
        {
            var writer = new WindowsNamedPipeWriter(output);
            try
            {
                var injected = false;
                writer.BeforeSubmitWriteForTests = () =>
                {
                    if (!injected)
                    {
                        injected = true;
                        writer.CancelPendingFlush();
                    }
                };

                var canceled = await writer.WriteAsync(new byte[] { 0x41 }).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.That(canceled.IsCanceled).IsTrue();
                await Assert.That(writer.UnflushedBytes).IsEqualTo(0L);

                var ok = await writer.WriteAsync(new byte[] { 0x42 }).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.That(ok.IsCanceled).IsFalse();
                await writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.That(output.ToArray().SequenceEqual(new byte[] { 0x42 })).IsTrue();
            }
            finally
            {
                await writer.CompleteAsync();
            }
        }
    }

    [Test]
    public async Task WriterOverRealNamedPipeLoopbackShouldPreserveExactBytesAcrossPreCanceledWrite()
    {
        var pipeName = $"sharplink-wnpw-{Guid.NewGuid():N}";
        await using var server = new System.IO.Pipes.NamedPipeServerStream(
            pipeName,
            System.IO.Pipes.PipeDirection.InOut,
            1,
            System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        await using var client = new System.IO.Pipes.NamedPipeClientStream(
            ".",
            pipeName,
            System.IO.Pipes.PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);

        var accept = server.WaitForConnectionAsync();
        await client.ConnectAsync(5_000);
        await accept.WaitAsync(TimeSpan.FromSeconds(5));

        var readerTask = Task.Run(async () =>
        {
            using var ms = new MemoryStream();
            await server.CopyToAsync(ms);
            return ms.ToArray();
        });

        var writer = new WindowsNamedPipeWriter(client);
        try
        {
            writer.CancelPendingFlush();
            var canceled = await writer.WriteAsync(new byte[] { 0xDE, 0xAD }).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(canceled.IsCanceled).IsTrue();
            await Assert.That(writer.UnflushedBytes).IsEqualTo(0L);

            var payloadB = new byte[] { 0x42, 0x43 };
            var ok = await writer.WriteAsync(payloadB).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(ok.IsCanceled).IsFalse();

            var tailC = new byte[] { 0x44, 0x45 };
            tailC.AsSpan().CopyTo(writer.GetSpan(tailC.Length));
            writer.Advance(tailC.Length);
            writer.Complete();
            await writer.CompleteAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(writer.RetainedBufferCapacityForTests).IsEqualTo(0);
        }
        finally
        {
            await writer.CompleteAsync();
            client.Dispose();
        }

        var received = await readerTask.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(received.SequenceEqual(new byte[] { 0x42, 0x43, 0x44, 0x45 })).IsTrue();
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
