using System;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Runtime;

namespace SharpLink.UnitTests.Runtime;

// Copied into a temporary candidate worktree, not a new shipped test suite.
public sealed class RetainedTcpPipeReaderEvidenceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task ExaminedButUnconsumedSegmentsCanExceed64KiBWithoutPrefetch()
    {
        var payload = Enumerable.Range(0, 96 * 1024 + 17).Select(i => (byte)(i * 17)).ToArray();
        using var stream = new SynchronousStream(payload);
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        try
        {
            long buffered = 0;
            while (buffered < payload.Length)
            {
                Ensure(!reader.TryRead(out _), "examined bytes must not be returned again before more input");
                var before = stream.Reads;
                var result = await reader.ReadAsync();
                Ensure(!result.IsCanceled && !result.IsCompleted && result.Buffer.Length > buffered,
                    "one read must add actual input");
                Ensure(stream.Reads == before + 1, "only one physical read per demand");
                buffered = result.Buffer.Length;
                Ensure(result.Buffer.ToArray().AsSpan().SequenceEqual(payload.AsSpan(0, (int)buffered)),
                    "fragmented input must be preserved in its original order");
                reader.AdvanceTo(result.Buffer.Start, result.Buffer.End);
            }

            var eof = await reader.ReadAsync();
            Ensure(eof.IsCompleted && eof.Buffer.Length == payload.Length && !eof.IsCanceled,
                "EOF must preserve the accumulated partial frame");
            var consumed = eof.Buffer.GetPosition(17);
            reader.AdvanceTo(consumed, consumed);
            Ensure(reader.TryRead(out var remainder), "unexamined retained input must remain available");
            Ensure(remainder.IsCompleted &&
                remainder.Buffer.ToArray().AsSpan().SequenceEqual(payload.AsSpan(17)),
                "partial consumption must preserve the suffix");
            reader.AdvanceTo(remainder.Buffer.End);
            var reads = stream.Reads;
            var empty = await reader.ReadAsync();
            Ensure(empty.IsCompleted && empty.Buffer.IsEmpty && stream.Reads == reads,
                "EOF is terminal and must not start another physical read");
            reader.AdvanceTo(empty.Buffer.End);
        }
        finally
        {
            await reader.CompleteAsync().AsTask().WaitAsync(Timeout);
        }
    }

    [Test]
    public async Task CancelNextReadAndCallerCancellationAreDistinctAndRecoverable()
    {
        using var stream = new ControlledStream();
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        try
        {
            reader.CancelPendingRead();
            var canceled = await reader.ReadAsync();
            Ensure(canceled.IsCanceled && !canceled.IsCompleted && canceled.Buffer.IsEmpty && stream.Reads == 0,
                "CancelPendingRead before demand must not issue IO");
            reader.AdvanceTo(canceled.Buffer.End);

            using var preCanceled = new CancellationTokenSource();
            preCanceled.Cancel();
            var preFailure = await Failure(reader.ReadAsync(preCanceled.Token));
            Ensure(preFailure is OperationCanceledException pre && pre.CancellationToken == preCanceled.Token &&
                stream.Reads == 0, "pre-canceled caller must receive its own token without IO");

            using var external = new CancellationTokenSource();
            var pending = reader.ReadAsync(external.Token);
            Ensure(!pending.IsCompleted, "expected suspended physical read");
            external.Cancel();
            var failure = await Failure(pending);
            Ensure(failure is OperationCanceledException oce && oce.CancellationToken == external.Token,
                "physical caller cancellation must preserve the original caller token");
            Ensure(stream.Active == false, "canceled operation must physically terminate");

            var next = reader.ReadAsync();
            Ensure(!next.IsCompleted, "cancellation must release ownership");
            stream.Publish(0x4a);
            var result = await next;
            Ensure(result.Buffer.Length == 1 && result.Buffer.FirstSpan[0] == 0x4a, "recovered payload");
            reader.AdvanceTo(result.Buffer.End);
        }
        finally
        {
            await reader.CompleteAsync().AsTask().WaitAsync(Timeout);
        }
    }

    [Test]
    public async Task CompletedCallerRegistrationCannotCancelTheNextPhysicalRead()
    {
        using var stream = new ControlledStream();
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        try
        {
            using var old = new CancellationTokenSource();
            var first = reader.ReadAsync(old.Token);
            stream.Publish(1);
            var firstResult = await first;
            reader.AdvanceTo(firstResult.Buffer.End);

            var second = reader.ReadAsync();
            old.Cancel();
            Ensure(!second.IsCompleted && stream.Active,
                "disposed caller registration must not cancel a later generation");
            stream.Publish(2);
            var secondResult = await second;
            Ensure(secondResult.Buffer.FirstSpan[0] == 2, "second generation payload");
            reader.AdvanceTo(secondResult.Buffer.End);
        }
        finally
        {
            await reader.CompleteAsync().AsTask().WaitAsync(Timeout);
        }
    }

    [Test]
    public async Task InlineCompletionDuringRegistrationDoesNotExposePrivateSource()
    {
        using var stream = new ControlledStream { CompleteOnSubscribe = true };
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        try
        {
            for (var i = 0; i < 1024; i++)
            {
                // Completion fires from the inner awaiter subscription, before
                // the outer ReadAsync has decided how to forward the result.
                var read = reader.ReadAsync();
                Ensure(read.IsCompletedSuccessfully && !stream.Active, "inline result must be consumable");
                var result = await read;
                Ensure(result.Buffer.Length == 1 && result.Buffer.FirstSpan[0] == 0x5a,
                    "every result must belong to its own generation");
                reader.AdvanceTo(result.Buffer.End);
            }

            stream.CompleteOnSubscribe = false;
            var pending = reader.ReadAsync();
            var consumer = pending.AsTask();
            stream.Publish(0x63);
            var last = await consumer.WaitAsync(Timeout);
            Ensure(last.Buffer.FirstSpan[0] == 0x63, "registered consumer must receive the next result");
            reader.AdvanceTo(last.Buffer.End);
        }
        finally
        {
            await reader.CompleteAsync().AsTask().WaitAsync(Timeout);
        }
    }

    [Test]
    public async Task PendingFaultReleasesOwnershipAndPreservesException()
    {
        using var stream = new ControlledStream();
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        try
        {
            var expected = new IOException("controlled physical read failure");
            var pending = reader.ReadAsync();
            stream.Fail(expected);
            Ensure(ReferenceEquals(expected, await Failure(pending)), "preserve exact failure");

            var next = reader.ReadAsync();
            stream.Publish(0x21);
            var result = await next;
            Ensure(result.Buffer.Length == 1 && result.Buffer.FirstSpan[0] == 0x21, "read after fault");
            reader.AdvanceTo(result.Buffer.End);
        }
        finally
        {
            await reader.CompleteAsync().AsTask().WaitAsync(Timeout);
        }
    }

    [Test]
    public async Task CompletionWaitsForPhysicalCancellationAndCanceledResultAdvance()
    {
        using var stream = new ControlledStream();
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        var pending = reader.ReadAsync();
        Ensure(stream.Active, "physical IO must be outstanding");
        var completion = reader.CompleteAsync().AsTask();
        var result = await pending.AsTask().WaitAsync(Timeout);
        try
        {
            Ensure(result.IsCanceled && !stream.Active && !completion.IsCompleted,
                "physical cancellation must finish but the canceled result still owns the buffer");
        }
        finally
        {
            reader.AdvanceTo(result.Buffer.End);
        }
        await completion.WaitAsync(Timeout);
        Ensure(await Failure(reader.ReadAsync()) is InvalidOperationException, "completed reader rejects reads");
    }

    [Test]
    public async Task CompletionWaitsForHeldDataAndDoesNotReturnItsSegments()
    {
        using var stream = new SynchronousStream(new byte[] { 3, 4, 5 });
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        var result = await reader.ReadAsync();
        var completion = reader.CompleteAsync().AsTask();
        try
        {
            Ensure(!completion.IsCompleted && result.Buffer.ToArray().AsSpan().SequenceEqual(new byte[] { 3, 4, 5 }),
                "completion cannot invalidate the held data");
        }
        finally
        {
            reader.AdvanceTo(result.Buffer.End);
        }
        await completion.WaitAsync(Timeout);
    }

    [Test]
    public void PrivateReadSourceCanRearmPastVersionRollover()
    {
        using var stream = new ControlledStream();
        var reader = new RetainedTcpPipeReader(stream);
        try
        {
            for (var i = 0; i < 70_000; i++)
            {
                var read = reader.ReadAsync();
                Ensure(!read.IsCompleted, "each generation must start pending");
                stream.Publish((byte)i);
                var result = read.GetAwaiter().GetResult();
                Ensure(result.Buffer.Length == 1 && result.Buffer.FirstSpan[0] == (byte)i,
                    "retained source must not replay an earlier generation");
                reader.AdvanceTo(result.Buffer.End);
            }
        }
        finally
        {
            reader.Complete();
        }
    }

    [Test]
    public async Task CompletionAtFinalStatusCheckDoesNotSubscribeAndRearms()
    {
        using var stream = new ControlledStream();
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        try
        {
            for (var i = 0; i < 1024; i++)
            {
                stream.BeforeStatus = () => stream.Publish((byte)i);
                var before = stream.Subscriptions;
                var completed = reader.ReadAsync();
                Ensure(completed.IsCompletedSuccessfully && !stream.Active &&
                    stream.Subscriptions == before,
                    "a completed physical read at the final check must not publish its subscription");
                var result = await completed;
                Ensure(result.Buffer.Length == 1 && result.Buffer.FirstSpan[0] == (byte)i,
                    "synchronous consumption must preserve the current payload");
                reader.AdvanceTo(result.Buffer.End);

                var pending = reader.ReadAsync();
                Ensure(!pending.IsCompleted && stream.Subscriptions == before + 1,
                    "discarding the unpublished arm must allow a new pending generation");
                var consumer = pending.AsTask();
                stream.Publish((byte)~i);
                var next = await consumer.WaitAsync(Timeout);
                Ensure(next.Buffer.Length == 1 && next.Buffer.FirstSpan[0] == (byte)~i,
                    "the next subscribed generation must not replay the discarded one");
                reader.AdvanceTo(next.Buffer.End);
            }
        }
        finally
        {
            await reader.CompleteAsync().AsTask().WaitAsync(Timeout);
        }
    }

    [Test]
    public async Task FaultAtFinalStatusCheckDiscardsUnpublishedArmAndReleasesOwnership()
    {
        using var stream = new ControlledStream();
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        try
        {
            var expected = new IOException("controlled completion before subscription");
            stream.BeforeStatus = () => stream.Fail(expected);
            Exception? observed = null;
            try
            {
                _ = await reader.ReadAsync().AsTask().WaitAsync(Timeout);
            }
            catch (Exception ex)
            {
                observed = ex;
            }
            Ensure(ReferenceEquals(expected, observed) && !stream.Active && stream.Subscriptions == 0,
                "a completed fault must preserve exception identity without subscribing");

            var pending = reader.ReadAsync();
            Ensure(!pending.IsCompleted && stream.Subscriptions == 1,
                "fault must release the unpublished arm and outer read ownership");
            stream.Publish(0x32);
            var result = await pending;
            Ensure(result.Buffer.Length == 1 && result.Buffer.FirstSpan[0] == 0x32,
                "read after completed fault must deliver fresh data");
            reader.AdvanceTo(result.Buffer.End);
        }
        finally
        {
            await reader.CompleteAsync().AsTask().WaitAsync(Timeout);
        }
    }

    [Test]
    public async Task CallerCancellationAtFinalStatusCheckDiscardsUnpublishedArmAndRecovers()
    {
        using var stream = new ControlledStream();
        var reader = new ReadOwnershipPipeReader(new RetainedTcpPipeReader(stream));
        try
        {
            using var caller = new CancellationTokenSource();
            stream.BeforeStatus = caller.Cancel;
            Exception? observed = null;
            try
            {
                _ = await reader.ReadAsync(caller.Token).AsTask().WaitAsync(Timeout);
            }
            catch (Exception ex)
            {
                observed = ex;
            }
            Ensure(observed is OperationCanceledException canceled &&
                canceled.CancellationToken == caller.Token && !stream.Active && stream.Subscriptions == 0,
                "completed cancellation must preserve caller identity without subscribing");

            var pending = reader.ReadAsync();
            Ensure(!pending.IsCompleted && stream.Subscriptions == 1,
                "caller cancellation must leave both read generations reusable");
            stream.Publish(0x71);
            var result = await pending;
            Ensure(result.Buffer.Length == 1 && result.Buffer.FirstSpan[0] == 0x71,
                "read after cancellation must not see the old cancellation");
            reader.AdvanceTo(result.Buffer.End);
        }
        finally
        {
            await reader.CompleteAsync().AsTask().WaitAsync(Timeout);
        }
    }

    private static async Task<Exception?> Failure(ValueTask<ReadResult> read)
    {
        try
        {
            _ = await read.AsTask().WaitAsync(Timeout);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    internal abstract class ReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class SynchronousStream(byte[] payload) : ReadStream
    {
        private int _offset;
        internal int Reads { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            var count = Math.Min(buffer.Length, payload.Length - _offset);
            payload.AsSpan(_offset, count).CopyTo(buffer.Span);
            _offset += count;
            return new(count);
        }
    }

    internal sealed class ControlledStream : ReadStream, IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;
        private Memory<byte> _buffer;
        private CancellationTokenRegistration _registration;
        private CancellationToken _token;
        private bool _pending;
        internal bool CompleteOnSubscribe { get; set; }
        internal Action? BeforeStatus { get; set; }
        internal int Subscriptions { get; private set; }
        internal int Reads { get; private set; }
        internal bool Active => _pending;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Ensure(!_pending && !buffer.IsEmpty, "concurrent physical read");
            _pending = true;
            _buffer = buffer;
            _token = cancellationToken;
            Reads++;
            _core.Reset();
            _registration = cancellationToken.UnsafeRegister(static state =>
            {
                var stream = (ControlledStream)state!;
                stream.Fail(new OperationCanceledException(stream._token));
            }, this);
            return new(this, _core.Version);
        }

        internal void Publish(byte value)
        {
            Ensure(_pending, "no physical read");
            _buffer.Span[0] = value;
            _core.SetResult(1);
        }

        internal void Fail(Exception error)
        {
            Ensure(_pending, "no physical read");
            _core.SetException(error);
        }

        int IValueTaskSource<int>.GetResult(short token)
        {
            try { return _core.GetResult(token); }
            finally
            {
                _registration.Dispose();
                _registration = default;
                _buffer = default;
                _token = default;
                _pending = false;
            }
        }

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token)
        {
            var before = BeforeStatus;
            BeforeStatus = null;
            before?.Invoke();
            return _core.GetStatus(token);
        }

        void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            Subscriptions++;
            _core.OnCompleted(continuation, state, token, flags);
            if (CompleteOnSubscribe)
                Publish(0x5a);
        }
    }
}
