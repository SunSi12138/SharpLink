using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

// Benchmark-only observation: ReadAsync returns its original ValueTask without an
// async wrapper, task conversion or per-read allocation. The underlying read must
// already be incomplete and its current data pulse pending before the next send.
internal sealed class AllocationReadProbe
{
    private ObservedReader? _reader;

    internal bool HasPendingRead => Volatile.Read(ref _reader)?.HasPendingRead ?? false;

    internal IServerTransportListener Wrap(IServerTransportListener listener) => new ObservedListener(listener, this);

    internal PipeReader Observe(SharedMemoryPipeReader inner)
    {
        var reader = new ObservedReader(inner);
        Volatile.Write(ref _reader, reader);
        return reader;
    }

    private sealed class ObservedListener(IServerTransportListener inner, AllocationReadProbe probe)
        : IServerTransportListener, IPerformanceProfileAwareTransport
    {
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;

        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
        {
            var connection = await inner.AcceptAsync(cancellationToken).ConfigureAwait(false);
            return new ObservedConnection(connection, probe.Observe((SharedMemoryPipeReader)connection.Input));
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        void IPerformanceProfileAwareTransport.BindPerformanceProfile(SharpLinkPerformanceProfile profile)
            => ((IPerformanceProfileAwareTransport)inner).BindPerformanceProfile(profile);
    }

    private sealed class ObservedConnection(ITransportConnection inner, PipeReader reader) : ITransportConnection
    {
        public string Id => inner.Id;
        public PipeReader Input => reader;
        public PipeWriter Output => inner.Output;
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class ObservedReader(SharedMemoryPipeReader inner) : PipeReader
    {
        private readonly Lock _gate = new();
        private long _readGeneration;
        private long _pendingReadGeneration;
        private bool _closed;

        internal bool HasPendingRead
        {
            get
            {
                lock (_gate)
                {
                    var generation = Volatile.Read(ref _readGeneration);
                    return !_closed &&
                           generation != 0 &&
                           generation == _pendingReadGeneration &&
                           inner.HasPendingDataWait &&
                           generation == Volatile.Read(ref _readGeneration);
                }
            }
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            // Advance before calling inner so HasPendingRead cannot attribute a new
            // pulse wait to the previously published read. Examine the ValueTask only
            // before giving it to the consumer: a pooled source is reset by GetResult.
            var generation = Interlocked.Increment(ref _readGeneration);
            var read = inner.ReadAsync(cancellationToken);
            lock (_gate)
                _pendingReadGeneration = read.IsCompleted ? 0 : generation;
            return read;
        }

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);
        public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);
        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => inner.AdvanceTo(consumed, examined);
        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
            lock (_gate)
                _closed = true;
            inner.Complete(exception);
        }

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            lock (_gate)
                _closed = true;
            return inner.CompleteAsync(exception);
        }
    }
}
