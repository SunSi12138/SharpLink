using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Transport.Quic.Tests;

internal static class SessionAdapterSmoke
{
    private const int Oversized = 80 * 1024 + 1;

    internal static async Task VerifyReaderAsync(CancellationToken token)
    {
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
        await VerifyNearbyBatchesAsync();
        await VectoredWriterSmoke.VerifyAsync();
        await VerifyBurstAsync();

        using var stream = new PendingWriteStream();
        using var previous = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var first = stream.Start(1, previous.Token);
        var source = stream.Token;
        stream.Finish();
        if ((await first).IsCanceled || source == previous.Token)
            throw new InvalidDataException("Unexpected cancellation or forwarded caller token.");

        var failed = stream.Start(2, caller.Token, Oversized);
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

        VerifyIdle(stream.Writer);

        var canceled = stream.Start(3, caller.Token, Oversized);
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

        VerifyIdle(stream.Writer);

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
            var pending = stopped.Start(6, sizeHint: Oversized);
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
            VerifyIdle(stopped.Writer);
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

    private static void VerifyIdle(QuicSessionConnection.SessionWriter writer)
    {
        if (writer.UnflushedBytes != 0 || writer.RetainedBufferCapacityForTests >= Oversized)
            throw new InvalidDataException("An idle writer retained a burst or unflushed bytes.");
    }

    private static async Task VerifyNearbyBatchesAsync()
    {
        using var stream = new PendingWriteStream();
        var writer = stream.Writer;
        const int batch = 16 * 1024;
        foreach (var length in new[] { 4096, batch })
        {
            writer.GetSpan(length)[length - 1] = 42;
            writer.Advance(length);
            var pending = writer.FlushAsync();
            if (stream.Buffer.Length != length || stream.Buffer.Span[^1] != 42)
                throw new InvalidDataException("Unexpected batch contents.");
            stream.Finish();
            await pending;
            VerifyIdle(writer);
        }
        var first = writer.GetMemory(batch);
        writer.Advance(0);
        if (!first.Equals(writer.GetMemory(batch + 1)))
            throw new InvalidDataException("A nearby batch size displaced the regular buffer.");
        writer.Advance(0);
        writer.Complete();
        stream.VerifyClosed(2);
    }

    private static async Task VerifyBurstAsync()
    {
        const int framed = 64 * 1024 + 39;
        const int burst = 16 * 1024 * 1024;
        using var stream = new PendingWriteStream();
        var writer = stream.Writer;
        var initial = writer.GetMemory();
        if (initial.IsEmpty)
            throw new InvalidDataException("A zero size hint returned an empty buffer.");
        foreach (var count in new[] { -1, initial.Length + 1 })
        {
            try
            {
                writer.Advance(count);
                throw new InvalidDataException("Writer accepted an invalid advance.");
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }
        writer.Advance(0);
        var regular = writer.GetMemory(framed);
        writer.Advance(framed);
        var first = writer.FlushAsync();
        stream.Finish();
        await first;
        VerifyIdle(writer);

        // Cross both the regular and oversized capacities in a single submission.
        writer.GetSpan(1)[0] = 1;
        writer.Advance(1);
        writer.GetMemory(Oversized).Span[0] = 2;
        writer.Advance(1);
        writer.GetSpan(burst - 2)[burst - 3] = 3;
        writer.Advance(burst - 2);
        var pending = writer.FlushAsync();
        var large = stream.Buffer;
        if (pending.IsCompleted || writer.UnflushedBytes != burst ||
            writer.RetainedBufferCapacityForTests < burst || large.Length != burst ||
            large.Span[0] != 1 || large.Span[1] != 2 || large.Span[^1] != 3)
            throw new InvalidDataException("Growth lost a prefix or submitted an incorrect length.");
        stream.Finish();
        await pending;
        VerifyIdle(writer);

        // Keep an independent reference so reuse is deterministic even if GC runs.
        if (!regular.Equals(writer.GetMemory(framed)))
            throw new InvalidDataException("The burst displaced a reusable framed payload buffer.");
        writer.Advance(0);
        ReadOnlyMemory<byte> next = writer.GetMemory(burst);
        if (!large.Equals(next[..burst]))
            throw new InvalidDataException("A live burst buffer was not reused.");
        writer.Advance(burst);
        var repeat = writer.FlushAsync();
        stream.Finish();
        await repeat;
        VerifyIdle(writer);

        // Close between Advance and Flush, with a second view still borrowed.
        writer.GetSpan(Oversized)[0] = 4;
        writer.Advance(1);
        var view = writer.GetMemory(1);
        await writer.CompleteAsync();
        view.Span[0] = 5;
        stream.VerifyClosed(3);

        using var inline = new InlineWriteStream();
        var sync = new QuicSessionConnection.SessionWriter(inline);
        foreach (var error in new Exception?[] { null, new IOException(), new OperationCanceledException() })
        {
            inline.Error = error;
            sync.GetSpan(Oversized)[0] = 6;
            sync.Advance(1);
            try
            {
                var result = sync.FlushAsync();
                if (!result.IsCompleted)
                    throw new InvalidDataException("An inline write did not complete immediately.");
                await result;
                if (error is not null)
                    throw new InvalidDataException("Lost an inline failure.");
            }
            catch (Exception ex) when (ex == error || ex is OperationCanceledException && error is OperationCanceledException)
            {
            }
            VerifyIdle(sync);
        }
        sync.Complete();

        // The transport and writer stay alive. No test-side memory view may keep the burst alive.
        using var sink = new InlineWriteStream();
        var idle = new QuicSessionConnection.SessionWriter(sink);
        var dropped = FlushCollectibleBurst(idle);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        if (dropped.TryGetTarget(out _))
            throw new InvalidDataException("An idle session kept the completed burst alive.");
        FlushCollectibleBurst(idle);
        idle.Complete();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<byte[]> FlushCollectibleBurst(QuicSessionConnection.SessionWriter writer)
    {
        var memory = writer.GetMemory(1024 * 1024);
        if (!MemoryMarshal.TryGetArray<byte>(memory, out var segment) || segment.Array is null)
            throw new InvalidDataException("Expected an array-backed QUIC writer.");
        memory.Span[0] = 6;
        writer.Advance(1);
        var flush = writer.FlushAsync();
        if (!flush.IsCompletedSuccessfully || flush.Result.IsCanceled)
            throw new InvalidDataException("The in-memory sink must complete inline.");
        return new WeakReference<byte[]>(segment.Array);
    }

    private sealed class InlineWriteStream : MemoryStream
    {
        internal Exception? Error { get; set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length != 1 || buffer.Span[0] != 6)
                throw new InvalidDataException("Unexpected inline submission.");
            if (Error is { } error)
                throw error;
            return ValueTask.CompletedTask;
        }
    }

    // Keep the transport buffer borrowed until the producer consumes the ValueTask.
    private sealed class PendingWriteStream : MemoryStream, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _write = new() { RunContinuationsAsynchronously = true };
        private int _submitted;
        private int _consumed;

        internal PendingWriteStream() => Writer = new QuicSessionConnection.SessionWriter(this);
        internal QuicSessionConnection.SessionWriter Writer { get; }
        internal CancellationToken Token { get; private set; }
        internal ReadOnlyMemory<byte> Buffer { get; private set; }

        internal ValueTask<FlushResult> Start(byte value, CancellationToken token = default, int sizeHint = 1)
        {
            Writer.GetSpan(sizeHint)[0] = value;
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
            if (_submitted != count || _consumed != count || Writer.UnflushedBytes != 0 ||
                Writer.RetainedBufferCapacityForTests != 0)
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
