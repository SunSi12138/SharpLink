using System.IO.Pipelines;
using System.Threading.Tasks.Sources;

namespace SharpLink.Transport.Quic.Tests;

internal static class SessionAdapterSmoke
{
    internal static async Task VerifyReaderAsync(CancellationToken token)
    {
        // A fully available batch should not require another read just for framing.
        const int batchBytes = 4 * (4096 + ProtocolV2Constants.HeaderBytes);
        using (var stream = new MemoryStream(new byte[batchBytes]))
        {
            var reader = new QuicSessionConnection.SessionReader(stream);
            var batch = await reader.ReadAsync(token);
            try
            {
                if (batch.IsCanceled || !batch.Buffer.IsSingleSegment || batch.Buffer.Length != batchBytes)
                    throw new InvalidDataException("Reader split a buffered four-frame batch.");
            }
            finally
            {
                reader.AdvanceTo(batch.Buffer.End);
                await reader.CompleteAsync();
            }
            if (!stream.CanRead)
                throw new InvalidDataException("Reader closed its session's stream.");
        }

        foreach (var pending in new[] { false, true })
        {
            var pipe = new Pipe();
            var reader = new QuicSessionConnection.SessionReader(pipe.Reader);
            if (reader.TryRead(out _))
                throw new InvalidDataException("Unexpected data in an empty pipe.");

            // Close with either a borrowed result or a read waiting for data.
            Task<ReadResult> read;
            if (pending)
                read = reader.ReadAsync(token).AsTask();
            else
            {
                await pipe.Writer.WriteAsync(new byte[] { 42 }, token);
                if (!reader.TryRead(out var buffered))
                    throw new InvalidDataException("Lost a buffered read.");
                read = Task.FromResult(buffered);
            }
            try
            {
                reader.TryRead(out _);
                throw new InvalidDataException("Accepted overlapping reads.");
            }
            catch (InvalidOperationException)
            {
            }

            var close = reader.CompleteAsync().AsTask();
            var again = reader.CompleteAsync().AsTask();
            var data = await read.WaitAsync(token);
            try
            {
                if (close.IsCompleted || again.IsCompleted || data.IsCanceled != pending ||
                    (!pending && (data.Buffer.Length != 1 || data.Buffer.FirstSpan[0] != 42)))
                    throw new InvalidDataException("Reader completed before the lease was returned.");
                try
                {
                    reader.TryRead(out _);
                    throw new InvalidDataException("Reader admitted a read during shutdown.");
                }
                catch (ObjectDisposedException)
                {
                }
            }
            finally
            {
                reader.AdvanceTo(data.Buffer.End);
            }
            await Task.WhenAll(close, again).WaitAsync(token);
            await pipe.Writer.CompleteAsync();
        }

        // A fault returns the lease immediately, without an AdvanceTo from the parser.
        var broken = new Pipe();
        var input = new QuicSessionConnection.SessionReader(broken.Reader);
        var error = new IOException("Read failed.");
        var faulted = input.ReadAsync(token);
        await broken.Writer.CompleteAsync(error);
        try
        {
            await faulted;
            throw new InvalidDataException("Missing read failure.");
        }
        catch (IOException ex) when (ex == error)
        {
        }
        await input.CompleteAsync().AsTask().WaitAsync(token);
    }

    internal static async Task VerifyWriterAsync()
    {
        using var stream = new PendingWriteStream();
        using var previous = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var first = stream.Start(1, previous.Token);
        var source = stream.Token;
        stream.Finish();
        if ((await first).IsCanceled || source == previous.Token)
            throw new InvalidDataException("Unexpected cancellation or forwarded caller token.");

        var failed = stream.Start(2, caller.Token);
        previous.Cancel();
        if (stream.Token != source || source.IsCancellationRequested)
            throw new InvalidDataException("Successful write did not detach its previous caller.");
        var error = new IOException("Write failed.");
        stream.Finish(error);
        try
        {
            await failed;
            throw new InvalidDataException("Missing write failure.");
        }
        catch (IOException ex) when (ex == error)
        {
        }

        var canceled = stream.Start(3, caller.Token);
        caller.Cancel();
        if (stream.Token == source || !stream.Token.IsCancellationRequested)
            throw new InvalidDataException("Failed write reused its source or lost cancellation.");
        source = stream.Token;
        stream.Finish(new OperationCanceledException(source));
        try
        {
            await canceled;
            throw new InvalidDataException("Caller cancellation did not propagate.");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
        }

        // A successful write can leave a transport callback registered. Cancellation of
        // the next write must reach only that write, even if it reuses the source.
        using (var next = new CancellationTokenSource())
        using (var borrowed = new PendingWriteStream())
        {
            var stale = false;
            var active = false;
            var write = borrowed.Start(9);
            var token = borrowed.Token;
            using var oldRegistration = token.Register(() => stale = true);
            borrowed.Finish();
            await write;
            var following = borrowed.Start(10, next.Token);
            using var currentRegistration = borrowed.Token.Register(() => active = true);
            next.Cancel();
            borrowed.Finish();
            await following;
            if (borrowed.Token != token || stale || !active)
                throw new InvalidDataException("Cancellation registrations crossed write boundaries.");
            borrowed.VerifyClosed(2);
        }

        // The transport can report success even when cancellation raced the send.
        using var late = new CancellationTokenSource();
        var raced = stream.Start(4, late.Token);
        if (stream.Token == source || stream.Token.IsCancellationRequested)
            throw new InvalidDataException("Canceled source leaked into the next write.");
        source = stream.Token;
        late.Cancel();
        stream.Finish();
        if ((await raced).IsCanceled || !source.IsCancellationRequested)
            throw new InvalidDataException("Lost a successful submission during cancellation.");
        var last = stream.Start(5);
        if (stream.Token == source || stream.Token.IsCancellationRequested)
            throw new InvalidDataException("Reused a source canceled during a successful write.");
        stream.Finish();
        await last;
        stream.VerifyClosed(5);

        foreach (var complete in new[] { false, true })
        {
            using var stopped = new PendingWriteStream();
            var pending = stopped.Start(6);
            if (complete)
                stopped.Writer.Complete();
            else
                stopped.Writer.CancelPendingFlush();
            if (!stopped.Token.IsCancellationRequested || stopped.Writer.UnflushedBytes != 1 ||
                pending.IsCompleted || stopped.Buffer.Span[0] != 6)
                throw new InvalidDataException("Stop released the pending submission early.");
            stopped.Finish(new OperationCanceledException(stopped.Token));
            if (!(await pending).IsCanceled)
                throw new InvalidDataException("Stop did not return a canceled flush.");
            stopped.VerifyClosed(1);
        }

        // Caller cancellation takes precedence even when the session stops too.
        using var both = new PendingWriteStream();
        var preCanceled = both.Start(7, caller.Token);
        if (!both.Token.IsCancellationRequested)
            throw new InvalidDataException("Pre-canceled token did not reach the transport.");
        both.Writer.Complete();
        both.Finish(new OperationCanceledException(both.Token));
        try
        {
            await preCanceled;
            throw new InvalidDataException("Stop hid caller cancellation.");
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
        }
        both.VerifyClosed(1);

        // Compete with the producer returning the successful write's idle source.
        for (var i = 0; i < 8; ++i)
        {
            using var closing = new PendingWriteStream();
            var pending = closing.Start(8);
            var close = Task.Run(() => closing.Writer.Complete());
            closing.Finish();
            if ((await pending).IsCanceled)
                throw new InvalidDataException("Stop hid a completed write.");
            await close;
            closing.VerifyClosed(1);
            try
            {
                await closing.Writer.FlushAsync();
                throw new InvalidDataException("Writer admitted a flush after completion.");
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    // Keep the transport buffer borrowed until the producer consumes the ValueTask.
    private sealed class PendingWriteStream : MemoryStream, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _write = new() { RunContinuationsAsynchronously = true };
        private int _submitted;
        private int _consumed;

        internal PendingWriteStream() => Writer = new QuicSessionConnection.SessionWriter(this);
        internal PipeWriter Writer { get; }
        internal CancellationToken Token { get; private set; }
        internal ReadOnlyMemory<byte> Buffer { get; private set; }

        internal ValueTask<FlushResult> Start(byte value, CancellationToken token = default)
        {
            Writer.GetSpan(1)[0] = value;
            Writer.Advance(1);
            var pending = Writer.FlushAsync(token);
            if (Buffer.Length != 1 || Buffer.Span[0] != value || !Token.CanBeCanceled)
                throw new InvalidDataException("Missing write or replayed bytes.");
            return pending;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_submitted != _consumed)
                throw new InvalidDataException("Overlapping submissions.");
            _write.Reset();
            _submitted++;
            Token = cancellationToken;
            Buffer = buffer;
            return new ValueTask(this, _write.Version);
        }

        internal void Finish(Exception? error = null)
        {
            if (error is null)
                _write.SetResult(true);
            else
                _write.SetException(error);
        }

        internal void VerifyClosed(int count)
        {
            Writer.Complete();
            Writer.Complete();
            if (_submitted != count || _consumed != count || Writer.UnflushedBytes != 0)
                throw new InvalidDataException("Write replayed, retained or consumed incorrectly.");
        }

        void IValueTaskSource.GetResult(short token)
        {
            _consumed++;
            _write.GetResult(token);
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _write.GetStatus(token);

        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _write.OnCompleted(continuation, state, token, flags);
    }
}
