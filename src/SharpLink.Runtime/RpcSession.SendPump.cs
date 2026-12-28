namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        private static readonly TimeSpan MaximumTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue);

        // Protocol-progress isolation constants (issue #163): the normal class
        // cannot occupy the final ProgressReserveBytes of the queue, and the
        // pump drains the progress queue at the loop top and between every
        // NormalFramesPerInterleave normal frames. The interleave frequency
        // bounds progress service, and ProgressFramesPerDrain bounds each
        // drain so a concurrent progress producer cannot starve the normal
        // queue forever (observable under LowLatency, where every flush
        // releases capacity and the progress channel never observes empty).
        private const int NormalFramesPerInterleave = 64;
        private const int ProgressFramesPerDrain = 256;
        private const int ProgressReserveMinimumBytes = 4 * 1024;
        private const int ProgressReserveMaximumBytes = 64 * 1024;
        private const int ProgressReserveDivisor = 512;

        private readonly PipeWriter _output;
        private readonly RpcSessionFlushPolicyState _flushPolicyState;
        private readonly Action _flushPolicyChanged;
        private readonly int _maxQueuedBytes;
        private readonly int _normalQueueLimit;
        private readonly TimeProvider _timeProvider;
        private readonly CancellationToken _sessionCancellation;
        private readonly Action<IRpcByteBufferWriter> _returnBuffer;
        private readonly RpcSession _session;
        private readonly Channel<OwnedFrame> _progressQueue;
        private readonly Channel<OwnedFrame> _normalQueue;
        private long _publishedWindowUpdates;
        private long _consumedWindowUpdates;
        private readonly Lock _admissionGate = new();
        private readonly WakeupSignal _wakeup = new();
        // Usually the pump Task itself. A genuinely capacity-waiting operation
        // replaces this cold lifetime slot with its intrinsic queue, which
        // retains the same Task until all physical cleanup has finished.
        [StructLayout(LayoutKind.Explicit, Size = 64)]
        internal struct CacheLinePad;

        private object _pumpLifetime;
        private PendingEnqueueQueue? _capacityChanged;
        private int _stopped;
        private int _faulted;
        internal readonly CacheLinePad _padQueuedBefore = default;
        private long _queuedBytes;
        internal readonly CacheLinePad _padQueuedAfter = default;

        internal bool IsStopRequested => Volatile.Read(ref _stopped) != 0;
        internal bool HasPendingIdleWait => _wakeup.HasPendingIdleWait;

        // Without a progress reserve, an empty queue admits one oversized frame.
        internal int MaxNormalFrameBytes => _normalQueueLimit == _maxQueuedBytes ? int.MaxValue : _normalQueueLimit;

        public SendPump(
            PipeWriter output,
            bool namedPipe,
            RpcSessionFlushPolicyState flushPolicyState,
            int maxQueuedBytes,
            TimeProvider timeProvider,
            CancellationToken sessionCancellation,
            Action<IRpcByteBufferWriter> returnBuffer,
            RpcSession session)
        {
            ArgumentNullException.ThrowIfNull(output);
            ArgumentNullException.ThrowIfNull(flushPolicyState);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueuedBytes);
            _output = output;
            _flushPolicyState = flushPolicyState;
            _maxQueuedBytes = maxQueuedBytes;
            _normalQueueLimit = maxQueuedBytes - ComputeProgressReserveBytes(maxQueuedBytes);
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            _sessionCancellation = sessionCancellation;
            _returnBuffer = returnBuffer ?? throw new ArgumentNullException(nameof(returnBuffer));
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _flushPolicyChanged = _wakeup.Signal;
            _flushPolicyState.RegisterChanged(_flushPolicyChanged);

            _progressQueue = CreateFrameQueue();
            _normalQueue = CreateFrameQueue();
            _pumpLifetime = RunAsync(namedPipe);
        }

        private static int ComputeProgressReserveBytes(int maxQueuedBytes)
        {
            // The headroom applies to production-sized queues. Below this
            // floor the queue is smaller than realistic frames and reserving a
            // slice would change the single-frame admission semantics that the
            // runtime's own small-queue tests rely on.
            if (maxQueuedBytes < 32 * 1024)
                return 0;
            var reserve = Math.Clamp(
                maxQueuedBytes / ProgressReserveDivisor,
                ProgressReserveMinimumBytes,
                ProgressReserveMaximumBytes);
            // Keep at least three quarters of a small queue available to the
            // normal class so a degenerate queue cannot become progress-only.
            return Math.Min(reserve, maxQueuedBytes / 4);
        }

        private bool HasProgressFrames() => _progressQueue.Reader.TryPeek(out _);

        private bool HasNormalFrames() => _normalQueue.Reader.TryPeek(out _);

        private static Channel<OwnedFrame> CreateFrameQueue()
            => Channel.CreateUnbounded<OwnedFrame>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        internal long CapturePendingWindowUpdates()
        {
            lock (_progressQueue)
            {
                return _publishedWindowUpdates > Volatile.Read(ref _consumedWindowUpdates)
                    ? _publishedWindowUpdates
                    : 0;
            }
        }

        private bool TryPublishWindowUpdate(OwnedFrame frame)
        {
            // Number only successful publications, in the exact order of the
            // progress FIFO. Reservation, telemetry, wakeups and writes to the
            // transport stay outside this producer-only critical section.
            lock (_progressQueue)
            {
                if (!_progressQueue.Writer.TryWrite(frame))
                    return false;
                _publishedWindowUpdates++;
                return true;
            }
        }

        public SendEnqueueResult TryEnqueue(OwnedFrame frame)
            => TryEnqueue(frame, returnFrameWhenFull: true);

        public SendEnqueueResult TryEnqueueForBackpressure(OwnedFrame frame)
            => TryEnqueue(frame, returnFrameWhenFull: false);

        private SendEnqueueResult TryEnqueue(OwnedFrame frame, bool returnFrameWhenFull)
        {
            var result = TryAppend(frame, pending: false);
            if (result == SendEnqueueResult.Closed || result == SendEnqueueResult.Full && returnFrameWhenFull)
                ReturnRejectedFrame(frame, result, reserved: false);
            return result;
        }

        internal void SignalAfterQueued() => _wakeup.SignalAfterQueued();

        // A pending publisher owns the wake and byte measurement on acceptance,
        // or the writer on rejection. Both paths can run callbacks outside its gate.
        internal SendEnqueueResult TryAppend(OwnedFrame frame, bool pending)
        {
            if (Volatile.Read(ref _stopped) != 0)
                return SendEnqueueResult.Closed;
            if (!TryReserve(frame.Length, frame.IsProtocolProgress, deferQueueMeasurement: pending))
                return SendEnqueueResult.Full;
            var queue = frame.IsProtocolProgress ? _progressQueue : _normalQueue;
            if (frame.IsWindowUpdate ? TryPublishWindowUpdate(frame) : queue.Writer.TryWrite(frame))
            {
                if (!pending)
                    SignalAfterQueued();
                return SendEnqueueResult.Accepted;
            }

            // The closed channel consumed neither the frame nor the reservation.
            // Stop already wakes waiters when a pending publisher holds its gate.
            Interlocked.Add(ref _queuedBytes, -frame.Length);
            if (!pending)
            {
                SharpLinkTelemetry.AddSendQueueBytes(-frame.Length);
                PulseCapacityWaiters();
            }
            return SendEnqueueResult.Closed;
        }

        public ValueTask<SendEnqueueResult> EnqueueAsync(
            OwnedFrame frame,
            CancellationToken cancellationToken)
        {
            bool reserved;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _stopped) != 0)
                    return FailUnreservedEnqueue(frame, _session.GetTerminalException());
                reserved = TryReserve(frame.Length, frame.IsProtocolProgress);
            }
            catch (Exception exception)
            {
                return FailUnreservedEnqueue(frame, exception);
            }

            try
            {
                if (!reserved)
                {
                    // No capacity pulse can make this frame fit, even on an empty
                    // queue. The normal oversized exception only applies without
                    // a progress reserve. Cancellation and stop were checked first.
                    if (!frame.IsProtocolProgress && frame.Length > MaxNormalFrameBytes)
                    {
                        ReturnRejectedFrame(frame, SendEnqueueResult.Full, reserved: false);
                        return ValueTask.FromResult(SendEnqueueResult.Full);
                    }
                    return EnqueueWhenFull(frame, cancellationToken);
                }

                if (Volatile.Read(ref _stopped) == 0 &&
                    (frame.IsProtocolProgress ? _progressQueue : _normalQueue).Writer.TryWrite(frame))
                {
                    _wakeup.SignalAfterQueued();
                    return ValueTask.FromResult(SendEnqueueResult.Accepted);
                }

                ReturnRejectedFrame(frame, SendEnqueueResult.Closed, reserved: true);
                return ValueTask.FromResult(SendEnqueueResult.Closed);
            }
            catch (Exception exception)
            {
                return ValueTask.FromException<SendEnqueueResult>(exception);
            }
        }

        private bool IsTimerFailureOrCancellation(Exception error, out bool timerFailure)
        {
            // Decide in the filter. Unwinding a custom timer's Change can run
            // shutdown and record the same exception object from Dispose.
            timerFailure = _wakeup.IsPumpTimerDisposalFailure(error);
            return timerFailure || (error is OperationCanceledException && _sessionCancellation.IsCancellationRequested);
        }

        private async Task RunAsync(bool namedPipe)
        {
            var pending = new List<OwnedFrame>(32);
            var pipeFlush = namedPipe ? new NamedPipeFlush(this, pending) : null;
            var terminalException = CreateTransportClosedException();
            Exception? flushCleanupFailure = null;
            var bytesAccumulated = 0;
            var batchStartTimestamp = 0L;

            try
            {
                while (true)
                {
                    if (!HasProgressFrames() && !HasNormalFrames())
                    {
                        if (Volatile.Read(ref _stopped) != 0)
                        {
                            // Either peek can predate a successful write. Stop publishes
                            // its flag before closing the writers, so seal both here before
                            // deciding whether the ordinary flush loop has finished.
                            CompleteFrameQueues();
                            if (!_sessionCancellation.IsCancellationRequested &&
                                (HasProgressFrames() || HasNormalFrames()))
                                continue;
                            break;
                        }

                        // Arm the reusable wakeup signal and always await it. WaitForPumpAsync
                        // consumes any signal that arrived before the arm was published,
                        // so a frame written between the empty-queue check above and the
                        // arm cannot leave the await hanging, and the arm never has to be
                        // abandoned. Idle wakeups allocate nothing.
                        var wakeup = _wakeup.WaitForPumpAsync();
                        await wakeup.ConfigureAwait(false);
                        continue;
                    }

                    if (await DrainProgressQueueAsync(pending).ConfigureAwait(false))
                    {
                        // Progress frames must not wait for a full batch:
                        // flush whatever the batch still holds (LowLatency
                        // already flushed per frame inside the drain).
                        if (pending.Count > 0)
                        {
                            await FlushAndReleaseAsync(pending).ConfigureAwait(false);
                            bytesAccumulated = 0;
                        }
                        batchStartTimestamp = 0;
                    }

                    var normalFramesSinceInterleave = 0;
                    while (_normalQueue.Reader.TryRead(out var frame))
                    {
                        // Terminal cleanup must own this frame before inspecting its
                        // memory or attempting any writes that could fail.
                        pending.Add(frame);
                        // Cancel stays behind its Request in the normal FIFO, but must
                        // also follow earlier receive credits on the progress FIFO.
                        if (frame.RequiresWindowUpdates && frame.RequiredWindowUpdates > _consumedWindowUpdates)
                        {
                            await DrainProgressBeforeCancelAsync(pending).ConfigureAwait(false);
                            bytesAccumulated = 0;
                        }

                        if (pending.Count == 1)
                            batchStartTimestamp = _timeProvider.GetTimestamp();

                        // The producer stamped the wire TimeBudget. Batching and writing
                        // never resample or rewrite a process-local deadline.
                        bytesAccumulated += frame.Length;

                        var flushPolicy = _flushPolicyState.Capture();
                        if (frame.ForceFlush || flushPolicy.FlushEveryFrame)
                        {
                            await FlushAndReleaseAsync(pending).ConfigureAwait(false);
                            bytesAccumulated = 0;
                            batchStartTimestamp = 0;
                        }
                        else if (bytesAccumulated >= flushPolicy.FlushSizeThreshold)
                        {
                            await FlushThresholdBatchAsync(pending, flushPolicy).ConfigureAwait(false);
                            bytesAccumulated = 0;
                            batchStartTimestamp = 0;
                        }

                        // Bounded progress interleave: the progress check is
                        // independent of flush boundaries, otherwise frames at
                        // or above the flush threshold would flush every time
                        // and the interleave would never fire, starving the
                        // progress queue while the normal queue never empties.
                        normalFramesSinceInterleave++;
                        if (normalFramesSinceInterleave >= NormalFramesPerInterleave)
                        {
                            normalFramesSinceInterleave = 0;
                            if (await DrainProgressQueueAsync(pending).ConfigureAwait(false))
                            {
                                if (pending.Count > 0)
                                {
                                    await FlushAndReleaseAsync(pending).ConfigureAwait(false);
                                    bytesAccumulated = 0;
                                }
                                batchStartTimestamp = 0;
                            }
                        }
                    }

                    if (pending.Count == 0)
                        continue;

                    // Profile batching still coalesces queued frames up to the configured
                    // latency bound before the transport flush; request deadlines no longer
                    // participate in that decision, they are enforced end to end by the
                    // caller's pending deadline and the remote cancellation path.
                    if (_flushPolicyState.Capture().ExplicitBatchWindowEnabled)
                    {
                        var framesReady = false;
                        while (true)
                        {
                            if (HasProgressFrames() || HasNormalFrames())
                            {
                                framesReady = true;
                                break;
                            }

                            var policy = _flushPolicyState.Capture();
                            if (policy.FlushEveryFrame ||
                                bytesAccumulated >= policy.FlushSizeThreshold ||
                                !policy.ExplicitBatchWindowEnabled)
                            {
                                break;
                            }

                            var deadline = SharpLinkTime.AddDuration(
                                batchStartTimestamp,
                                policy.MaxLatency,
                                _timeProvider.TimestampFrequency);
                            var remaining = SharpLinkTime.GetRemaining(
                                deadline,
                                _timeProvider.GetTimestamp(),
                                _timeProvider.TimestampFrequency);
                            if (remaining == TimeSpan.Zero)
                                break;

                            // A delayed signal may belong to a frame we already drained.
                            // Recheck stop, queues and policy after clearing that latch.
                            _wakeup.ConsumeLatched();
                            if (Volatile.Read(ref _stopped) != 0)
                                break;
                            if (HasProgressFrames() || HasNormalFrames())
                            {
                                framesReady = true;
                                break;
                            }
                            if (!ReferenceEquals(policy, _flushPolicyState.Capture()))
                                continue;

                            // The pump consumes the arm directly. A wake or policy change
                            // rechecks the original batch window; only the last timer slice
                            // under the same policy can expire it.
                            var delay = remaining > MaximumTimerDelay ? MaximumTimerDelay : remaining;
                            var wait = _wakeup.WaitForBatchAsync(_timeProvider, delay, policy.MaxLatency, out var reusable);
                            var woke = await wait.ConfigureAwait(false);
                            if (reusable && woke)
                                _wakeup.DisarmReusablePositiveWait();
                            if (ReferenceEquals(policy, _flushPolicyState.Capture()) &&
                                !woke && remaining <= MaximumTimerDelay)
                            {
                                break;
                            }
                        }

                        if (framesReady && (HasProgressFrames() || HasNormalFrames()))
                            continue;
                    }

                    await (pipeFlush is null ? FlushAndReleaseAsync(pending) : pipeFlush.Begin()).ConfigureAwait(false);
                    bytesAccumulated = 0;
                    batchStartTimestamp = 0;
                }
            }
            catch (Exception ex) when (IsTimerFailureOrCancellation(ex, out var timerFailure))
            {
                if (timerFailure)
                {
                    terminalException = NormalizeTransportException(ex);
                    // A prior shutdown or read fault already owns the disconnect.
                    // Join the timer failure after draining instead of losing it.
                    if (!ReportFaultOnce(terminalException))
                        flushCleanupFailure = ex;
                }
            }
            catch (FlushCleanupException ex)
            {
                flushCleanupFailure = ex.Failure;
                terminalException = ex.PublishedCause ?? NormalizeTransportException(ex.Failure);
                // A throwing lifetime callback must not bypass the joined writer
                // failures or the errors collected by the terminal drain below.
                try { ReportFaultOnce(terminalException, ex.PublishedCause is not null); }
                catch (Exception callbackFailure)
                {
                    flushCleanupFailure = CombineCleanupExceptions(flushCleanupFailure, callbackFailure);
                }
            }
            catch (Exception ex)
            {
                terminalException = NormalizeTransportException(ex);
                ReportFaultOnce(terminalException);
            }
            finally
            {
                // Faults can bypass the graceful stop check. Seal publication
                // before the terminal drain on every exit.
                Interlocked.Exchange(ref _stopped, 1);
                CompleteFrameQueues();
                _flushPolicyState.UnregisterChanged(_flushPolicyChanged);
                _wakeup.DisposeReusablePositiveWait();
                try { DrainTerminalFrames(pending, terminalException); }
                catch (Exception ex) when (flushCleanupFailure is not null)
                {
                    flushCleanupFailure = CombineCleanupExceptions(flushCleanupFailure, ex);
                }
            }

            if (flushCleanupFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(flushCleanupFailure).Throw();
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask DrainProgressBeforeCancelAsync(List<OwnedFrame> pending)
        {
            var cancel = pending[^1];
            pending.RemoveAt(pending.Count - 1);
            try
            {
                // This fixed target excludes later credits, unrelated progress
                // after the last required update, and unpublished reservations.
                var target = cancel.RequiredWindowUpdates;
                while (_consumedWindowUpdates < target)
                {
                    if (!await DrainProgressQueueAsync(pending, target).ConfigureAwait(false))
                        throw new InvalidOperationException("A published WindowUpdate was missing from the progress queue.");
                    if (pending.Count > 0)
                        await FlushAndReleaseAsync(pending).ConfigureAwait(false);
                }
            }
            finally
            {
                // Even on a failed progress flush, terminal cleanup owns this
                // dequeued Cancel and must release its reservation and receipt.
                pending.Add(cancel);
            }
        }

        // Only the pump consumes this operation, once, before starting another drain.
        // Reuse the async frame when a LowLatency progress flush genuinely suspends.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> DrainProgressQueueAsync(List<OwnedFrame> pending, long target = long.MaxValue)
        {
            var drainedCount = 0;
            while (drainedCount < ProgressFramesPerDrain &&
                   _progressQueue.Reader.TryRead(out var frame))
            {
                pending.Add(frame);
                drainedCount++;
                if (frame.IsWindowUpdate)
                    Volatile.Write(ref _consumedWindowUpdates, _consumedWindowUpdates + 1);
                if (_flushPolicyState.Capture().FlushEveryFrame)
                    await FlushAndReleaseAsync(pending).ConfigureAwait(false);
                if (frame.IsWindowUpdate && _consumedWindowUpdates == target)
                    break;
            }
            return drainedCount != 0;
        }

        // Copy the already serialized batch into one output span at flush time
        // to keep transport segments large even when individual frames are small.
        private void WritePendingBatch(List<OwnedFrame> pending)
        {
            var length = 0;
            for (var index = 0; index < pending.Count; index++)
                length = checked(length + pending[index].Length);
            if (length == 0)
                return;

            if (_output is SharedMemoryPipeWriter shared)
                CopySharedMemoryBatch(shared, pending, length);
            else
                CopyPendingBatch(pending, length);
            SharpLinkTelemetry.RecordSentBytes(length);
        }

        private void CopySharedMemoryBatch(SharedMemoryPipeWriter writer, List<OwnedFrame> pending, int length)
        {
            // A read-side failure can start transport disposal before Stop has
            // joined this pump, including during the handshake.
            writer.EnterPumpCopy();
            try
            {
                CopyPendingBatch(pending, length);
            }
            finally
            {
                writer.ExitPumpCopy();
            }
        }

        private void CopyPendingBatch(List<OwnedFrame> pending, int length)
        {
            var destination = _output.GetSpan(length);
            var offset = 0;
            for (var index = 0; index < pending.Count; index++)
            {
                var frame = pending[index];
                if (frame.Length == 0)
                    continue;
                frame.Memory.Span.CopyTo(destination[offset..]);
                offset += frame.Length;
            }
            _output.Advance(offset);
        }

        private ValueTask FlushThresholdBatchAsync(List<OwnedFrame> pending, RpcSessionFlushPolicyGeneration policy)
            => pending.Count == 1 && !policy.ExplicitBatchWindowEnabled &&
               _session._transport is TlsStreamTransportConnection &&
               _session.RuntimeContext.PerformanceProfile == SharpLinkPerformanceProfile.Balanced &&
               pending[0].Length >= 16 * 1024 && pending[0].Owner is PooledByteBufferWriter
                ? WriteTlsFrameAsync(pending, pending[0].Memory)
                : FlushAndReleaseAsync(pending);

        // The built-in stream PipeWriter writes and flushes the supplied plaintext.
        // Keep its array leased in pending through the write, even on cancellation.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask WriteTlsFrameAsync(List<OwnedFrame> pending, ReadOnlyMemory<byte> memory)
        {
            SharpLinkTelemetry.RecordSentBytes(memory.Length);
            var result = await _output.WriteAsync(memory, _sessionCancellation).ConfigureAwait(false);
            if (result.IsCanceled || result.IsCompleted)
                throw CreateTransportClosedException();
            ReleaseFlushedBatch(pending);
        }

        // Every caller directly awaits once; ownership stays with pending until the
        // transport await finishes or the pump's terminal drain releases the batch.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask FlushAndReleaseAsync(List<OwnedFrame> pending)
        {
            if (pending.Count == 0)
                return;

            WritePendingBatch(pending);
            var flush = _output.FlushAsync(_sessionCancellation);
            var result = await flush.ConfigureAwait(false);
            if (result.IsCanceled || result.IsCompleted)
                throw CreateTransportClosedException();
            ReleaseFlushedBatch(pending);
        }

        private bool TryReserve(int bytes, bool isProtocolProgress, bool deferQueueMeasurement = false)
        {
            if (bytes < 0)
                return false;
            if (bytes == 0)
                return true;

            // Protocol-progress frames may use the full queue budget; normal
            // frames may not occupy the reserved progress headroom. A normal
            // frame larger than its limit is rejected, even on an empty queue,
            // so it cannot consume the reserve and break liveness isolation
            // under transport saturation. When the queue is too small to hold
            // any reserve the headroom does not exist and the base single-frame
            // oversized exception is preserved; progress frames keep the base
            // oversized semantics (admitted once when the queue is empty).
            var limit = isProtocolProgress ? _maxQueuedBytes : _normalQueueLimit;
            var maxCurrent = limit - bytes;
            if (maxCurrent < 0)
            {
                if (!isProtocolProgress && _normalQueueLimit != _maxQueuedBytes)
                    return false;
                maxCurrent = 0;
            }

            // A speculative addition can hide progress headroom and leave a waiter
            // asleep after rollback. Retry with the count returned by the failed CAS
            // so competing publishers need no second load or compensating release.
            var current = Volatile.Read(ref _queuedBytes);
            while (current <= maxCurrent)
            {
                var observed = Interlocked.CompareExchange(ref _queuedBytes, current + bytes, current);
                if (observed == current)
                {
                    if (!deferQueueMeasurement)
                        SharpLinkTelemetry.AddSendQueueBytes(bytes);
                    return true;
                }
                current = observed;
            }
            return false;
        }

        private void ReleaseFlushedBatch(List<OwnedFrame> pending)
        {
            var count = pending.Count;
            var touched = 0;
            long releasedBytes = 0;
            var hasEmission = false;
            Exception? failure = null;
            SharpLinkException? publishedCause = null;
            try
            {
                while (touched < count)
                {
                    // Return may hand the writer to its next caller before it throws.
                    // Even that owner must never be replayed by terminal drain.
                    var frame = pending[touched++];
                    releasedBytes += frame.Length;
                    hasEmission |= frame.HasEmissionObservation;
                    _returnBuffer(frame.Owner);
                }
            }
            catch (Exception error)
            {
                failure = error;
                // The output flush succeeded, but returning this owner failed.
                // Seal admission before refunding bytes can promote a waiting
                // producer. Settle flushed receipts before disconnect callbacks.
                var terminal = NormalizeTransportException(error);
                if (PublishFaultAndSeal(terminal))
                    publishedCause = terminal;
            }

            var failedReturn = failure is not null;
            try
            {
                try { ReleaseQueuedBytesBatch(releasedBytes, deferMeasurement: failedReturn); }
                catch (Exception error) { failure = CombineCleanupExceptions(failure, error); }

                // The transport already flushed this prefix. Deliver each receipt
                // exactly once even if an earlier callback failed during cleanup.
                if (hasEmission)
                {
                    for (var i = 0; i < touched; i++)
                    {
                        if (!pending[i].HasEmissionObservation)
                            continue;
                        try { pending[i].CompleteEmission(null); }
                        catch (Exception error) { failure = CombineCleanupExceptions(failure, error); }
                    }
                }
            }
            finally
            {
                if (touched == count)
                    pending.Clear();
                else
                    pending.RemoveRange(0, touched);
            }

            // A synchronous refund listener can start disposal, canceling a
            // lifetime-bound receipt or joining the drain from cancellation.
            // On failed return, settle both before exposing the refund.
            if (failedReturn && releasedBytes != 0)
                SharpLinkTelemetry.AddSendQueueBytes(-releasedBytes);
            if (failure is not null)
                throw new FlushCleanupException(failure, publishedCause);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ReleaseQueuedBytesBatch(long releasedBytes, bool deferMeasurement)
        {
            if (releasedBytes != 0)
            {
                Interlocked.Add(ref _queuedBytes, -releasedBytes);
                if (!deferMeasurement)
                    SharpLinkTelemetry.AddSendQueueBytes(-releasedBytes);
            }
            PulseCapacityWaiters();
        }

        private sealed class FlushCleanupException(Exception failure, SharpLinkException? published) : Exception(null, failure)
        {
            internal Exception Failure => InnerException!;
            internal SharpLinkException? PublishedCause => published;
        }

        private void CompleteReserved(
            OwnedFrame frame,
            Exception? exception,
            bool completeFlushWaiter = true,
            PendingEnqueue? reservation = null)
        {
            // Capture the identity before returning the writer: returning a pooled writer
            // invalidates its bytes and permits another producer to reuse that buffer.
            OwnedFrame.RequestFailure? failure = null;
            Exception? cleanupFailure = null;
            if (exception is not null && completeFlushWaiter)
            {
                try { failure = frame.CaptureRequestFailure(); }
                catch (Exception error) { cleanupFailure = error; }
            }

            // Return and completion may both throw for the same frame. Settle each
            // owner once and preserve both failures for the joined pump cleanup.
            try { _returnBuffer(frame.Owner); }
            catch (Exception error) { cleanupFailure = CombineCleanupExceptions(cleanupFailure, error); }

            Interlocked.Add(ref _queuedBytes, -frame.Length);
            if (reservation is null)
                SharpLinkTelemetry.AddSendQueueBytes(-frame.Length);
            else
                reservation.RecordReservationOrRelease(frame.Length);
            if (completeFlushWaiter && frame.HasEmissionObservation)
            {
                try { frame.CompleteEmission(exception); }
                catch (Exception error) { cleanupFailure = CombineCleanupExceptions(cleanupFailure, error); }
            }
            PulseCapacityWaiters();
            // This belongs to the pump's existing lifetime. There is no detached task,
            // and no admission lock is held while the pending-call owner completes it.
            if (failure is { } request)
            {
                try { request.Observer.OnRequestEmissionFailure(request.RequestId, exception!); }
                catch (Exception error) { cleanupFailure = CombineCleanupExceptions(cleanupFailure, error); }
            }
            if (cleanupFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        }

        private void ReturnUnreserved(OwnedFrame frame)
        {
            _returnBuffer(frame.Owner);
        }

        public long QueuedBytes => Volatile.Read(ref _queuedBytes);

        internal Task Execution
        {
            get
            {
                var lifetime = Volatile.Read(ref _pumpLifetime);
                return lifetime is Task task ? task : ((PendingEnqueueQueue)lifetime).PumpTask;
            }
        }

        public async ValueTask WaitForStopAsync()
        {
            try
            {
                await Execution.ConfigureAwait(false);
            }
            finally
            {
                // Stop prevents new pending nodes. Join cancellation/failed
                // reservation cleanup even when the pump itself has finished.
                await CaptureBackpressuredSendDrain().ConfigureAwait(false);
            }
        }
    }
}
