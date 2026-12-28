using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace SharpLink.Transport.Quic.Tests;

// One instance per measured peer. Each direction has a single owner. Snapshot only
// after shutdown, so the hot path needs no locks or publication of borrowed memory.
internal sealed class ProbeIo(int quantum = 0, string strategy = "default")
{
    internal readonly record struct Sample(long Started, long Finished, long BeforeBytes, long Bytes, string Outcome)
    {
        internal long Duration => Finished - Started;
    }

    internal sealed record Series(long Count, long Ticks, Sample[] Longest);

    internal readonly record struct Progress(int Slot, long Waiting, long LastWrite, long ByteDelta)
    {
        internal bool Active(long now) => Slot >= 0 && Waiting > 0 && LastWrite > 0 && LastWrite <= now &&
            (Waiting - LastWrite) * 1000 <= 80 * Stopwatch.Frequency && now - LastWrite <= Stopwatch.Frequency;

        internal bool Delayed(long now) => Active(now) && (now - Waiting) * 1000 >= 80 * Stopwatch.Frequency &&
            ByteDelta >= 512 * 1024;
    }

    internal readonly record struct Decision(long At, long Flushed, Progress Peer, bool Updated);

    internal sealed record Report(string SessionId, long Opened, long Closing, long LastAdvance, long LastFlush,
        long ConsumedBytes, long FlushedBytes, Series ReadWait, Series ReadHeld, Series ReadGap,
        Series FlushWait, Series FlushGap, int Quantum, string Strategy,
        int PriorityUpdates, Decision[] PriorityChecks, int PriorityFailures);

    private sealed class Intervals
    {
        private readonly Sample[] _top = new Sample[8];
        private long _count;
        private long _ticks;

        internal void Add(long started, long finished, long before, long bytes, string outcome = "ok")
        {
            var duration = finished - started;
            _ticks += duration;
            var i = (int)Math.Min(_count++, _top.Length);
            if (i == _top.Length && duration <= _top[^1].Duration)
                return;
            i = Math.Min(i, _top.Length - 1);
            while (i > 0 && duration > _top[i - 1].Duration)
            {
                _top[i] = _top[i - 1];
                i--;
            }
            _top[i] = new Sample(started, finished, before, bytes, outcome);
        }

        internal Series Snapshot() => new(_count, _ticks, _top[..(int)Math.Min(_count, _top.Length)]);
    }

    // One writer and one reader per slot. These samples are only hints. A
    // writer never waits for a peer or mutates that peer's native stream.
    internal sealed class Activity
    {
        internal const int Capacity = 3;
        private readonly long[] _waiting = new long[Capacity];
        private readonly long[] _sent = new long[Capacity];

        internal void Reading(int slot, long since) => Volatile.Write(ref _waiting[slot], since);
        internal void Sent(int slot, long when) => Volatile.Write(ref _sent[slot], when);
        internal long ReadStart(int slot) => Volatile.Read(ref _waiting[slot]);
        internal long LastWrite(int slot) => Volatile.Read(ref _sent[slot]);
    }

    internal sealed class Observer(Activity activity, int owner)
    {
        private readonly long[] _seen = new long[Activity.Capacity];
        private readonly long[] _baseline = new long[Activity.Capacity];

        internal Progress Sample(long now, long sent)
        {
            var result = new Progress(-1, 0, 0, 0);
            for (var i = 0; i < Activity.Capacity; i++)
            {
                if (i == owner)
                    continue;
                var start = activity.ReadStart(i);
                if (start != _seen[i])
                {
                    _seen[i] = start;
                    _baseline[i] = sent;
                }
                if (start <= 0 || start > now)
                    continue;
                var peer = new Progress(i, start, activity.LastWrite(i), sent - _baseline[i]);
                if (!peer.Active(now) || start != activity.ReadStart(i))
                    continue;
                if (result.Slot < 0 || peer.Waiting < result.Waiting)
                    result = peer;
            }
            return result;
        }
    }

    private sealed class StreamStats(string id, int quantumBytes, string policy, Activity? activity, int slot)
    {
        internal readonly int Quantum = quantumBytes;
        // The fixed workload stays below 4096 updates even if one stream
        // carries every application request at the smallest measured quantum.
        private readonly Decision[] _decisions = quantumBytes == 0 ? [] : new Decision[4096];
        private int _checks = 0;
        private int _updates = 0;
        internal int PriorityFailures { get; set; }

        private readonly Observer? _observer = activity is null ? null : new(activity, slot);
        internal void Reading(long since) => activity?.Reading(slot, since);
        internal void Sent(long when) => activity?.Sent(slot, when);

        internal void Check(QuicSessionConnection session, long now)
        {
#if NET11_0_OR_GREATER
            if (_checks == _decisions.Length)
                throw new InvalidDataException("Priority trace capacity exceeded.");
            var peer = _observer!.Sample(now, FlushedBytes);
            var update = policy == "q64" || (policy == "lag" && peer.Delayed(now));
            if (update)
            {
                if (!session.TryRotateSendPriority())
                    return;
                _updates++;
            }
            _decisions[_checks++] = new Decision(now, FlushedBytes, peer, update);
#endif
        }
        internal readonly long Opened = Stopwatch.GetTimestamp();
        internal long Closing;
        internal long LastAdvance, ConsumedBytes;
        internal long LastFlush, FlushedBytes;
        internal readonly Intervals ReadWait = new(), ReadHeld = new(), ReadGap = new();
        internal readonly Intervals FlushWait = new(), FlushGap = new();

        internal Report Snapshot() => new(id, Opened, Closing, LastAdvance, LastFlush,
            ConsumedBytes, FlushedBytes, ReadWait.Snapshot(), ReadHeld.Snapshot(), ReadGap.Snapshot(),
            FlushWait.Snapshot(), FlushGap.Snapshot(), Quantum, policy, _updates, _decisions[.._checks], PriorityFailures);
    }

    private readonly List<StreamStats> _streams = [];
    private readonly Activity? _activity = quantum > 0 ? new() : null;
    private Guid? _observedConnection;

    internal Report[] Snapshot() => _streams.Select(stream => stream.Snapshot()).ToArray();

    internal ITransportConnection Wrap(ITransportConnection session)
    {
        if (session is not QuicSessionConnection quic)
            throw new ArgumentException("Expected a QUIC session.", nameof(session));
        lock (_streams)
        {
            if (_streams.Count >= 64)
                throw new InvalidDataException("Exceeded the fixed probe session limit.");
            if (_activity is not null && (_streams.Count >= Activity.Capacity ||
                (_observedConnection ??= quic.PhysicalConnectionId) != quic.PhysicalConnectionId))
                throw new InvalidDataException("Sibling observation requires one physical connection.");
            var stats = new StreamStats(quic.Id, quantum, strategy, _activity, _streams.Count);
            _streams.Add(stats);
            return new Connection(quic, stats);
        }
    }

    internal IServerTransportListener Wrap(IServerTransportListener listener) => new Listener(listener, this);

    private sealed class Listener(IServerTransportListener inner, ProbeIo owner) : IServerTransportListener
    {
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            var session = await inner.AcceptAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return owner.Wrap(session);
            }
            catch
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private sealed class Connection(QuicSessionConnection inner, StreamStats stats) : ITransportConnection
    {
        public string Id => inner.Id;
        public EndPoint LocalEndPoint => inner.LocalEndPoint;
        public EndPoint RemoteEndPoint => inner.RemoteEndPoint;
        public PipeReader Input { get; } = new Reader(inner.Input, stats);
        public PipeWriter Output { get; } = new Writer(inner, stats);

        public ValueTask DisposeAsync()
        {
            Interlocked.CompareExchange(ref stats.Closing, Stopwatch.GetTimestamp(), 0);
            stats.Reading(0);
            return inner.DisposeAsync();
        }
    }

    private sealed class Reader(PipeReader inner, StreamStats stats) : PipeReader
    {
        private long _ready = stats.Opened;
        private long _returned;
        private ReadOnlySequence<byte> _lease;

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            var started = Stopwatch.GetTimestamp();
            ReadResult result;
            try
            {
                var read = inner.ReadAsync(cancellationToken);
                stats.Reading(started);
                try
                {
                    result = await read.ConfigureAwait(false);
                }
                finally
                {
                    stats.Reading(0);
                }
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                // A rejected overlapping read must leave the current lease untouched.
                _ready = Record(started, 0, ex is OperationCanceledException ? "canceled" : "faulted");
                throw;
            }
            Borrow(started, result);
            return result;
        }

        public override bool TryRead(out ReadResult result)
        {
            var started = Stopwatch.GetTimestamp();
            if (!inner.TryRead(out result))
                return false;
            Borrow(started, result);
            return true;
        }

        private void Borrow(long started, ReadResult result)
        {
            _lease = result.Buffer;
            _returned = Record(started, _lease.Length, result.IsCanceled ? "canceled" : result.IsCompleted ? "eof" : "ok");
        }

        private long Record(long started, long available, string outcome)
        {
            var finished = Stopwatch.GetTimestamp();
            stats.ReadGap.Add(_ready, started, stats.ConsumedBytes, 0);
            stats.ReadWait.Add(started, finished, stats.ConsumedBytes, available, outcome);
            return finished;
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            var advanced = Stopwatch.GetTimestamp();
            long bytes;
            try
            {
                // A suffix may be returned again. Only count the consumed prefix.
                bytes = _lease.Slice(0, consumed).Length;
            }
            finally
            {
                _lease = default;
                inner.AdvanceTo(consumed, examined);
            }
            stats.ReadHeld.Add(_returned, advanced, stats.ConsumedBytes, bytes);
            stats.ConsumedBytes += bytes;
            stats.LastAdvance = _ready = advanced;
        }
    }

    private sealed class Writer(QuicSessionConnection session, StreamStats stats) : PipeWriter
    {
        private readonly PipeWriter inner = session.Output;
#if NET11_0_OR_GREATER
        private long _next = stats.Quantum;

        // Once a quantum of locally completed writes has accumulated, give
        // equal-priority peers a chance before submitting more data. MsQuic may
        // requeue a pending stream on a priority change. Actual progress is
        // measured at the receiver, never inferred from setting the property.
        private void Rotate()
        {
            try
            {
                stats.Check(session, Stopwatch.GetTimestamp());
            }
            catch
            {
                stats.PriorityFailures++;
                throw;
            }
            // A single large write can cross several quanta. Only rotate once.
            _next = stats.FlushedBytes - stats.FlushedBytes % stats.Quantum + stats.Quantum;
        }
#endif

        public override bool CanGetUnflushedBytes => inner.CanGetUnflushedBytes;
        public override long UnflushedBytes => inner.UnflushedBytes;
        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);
        public override void Advance(int bytes) => inner.Advance(bytes);
        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            var bytes = inner.UnflushedBytes;
            var outcome = "faulted";
            var started = Stopwatch.GetTimestamp();
            try
            {
#if NET11_0_OR_GREATER
                if (stats.Quantum != 0 && bytes > 0 && stats.FlushedBytes >= _next)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Rotate();
                }
#endif
                var result = await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
                outcome = result.IsCanceled ? "canceled" : "ok";
                return result;
            }
            catch (OperationCanceledException)
            {
                outcome = "canceled";
                throw;
            }
            finally
            {
                var finished = Stopwatch.GetTimestamp();
                if (outcome == "ok" && bytes > 0)
                    stats.Sent(finished);
                var previous = stats.LastFlush == 0 ? stats.Opened : stats.LastFlush;
                stats.FlushGap.Add(previous, started, stats.FlushedBytes, bytes);
                stats.FlushWait.Add(started, finished, stats.FlushedBytes, bytes, outcome);
                // Successful completion of the local stream write says nothing about peer ACKs.
                if (outcome == "ok")
                    stats.FlushedBytes += bytes;
                stats.LastFlush = finished;
            }
        }
    }
}
