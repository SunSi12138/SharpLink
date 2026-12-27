using SharpLink.Client;

namespace SharpLink.UnitTests.Runtime;

public sealed class PendingRequestWireRetryTests
{
    private const int Limit = 128;
    private const ushort Detail = 0x1234;
    private const string Message = "retry λ";

    [Test]
    public async Task PeekedUnavailableMustValidateBeforeClaimingEvenALateResponse()
    {
        using var table = PendingRequestTableTestFixture.Create(1);
        var observer = new Observer();
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default,
            CancellationToken.None, out var id, observer);
        var valid = Unavailable();
        var malformed = valid.ToArray();
        malformed[^1] = 0xFF;
        var trailing = valid.ToArray();
        Array.Resize(ref trailing, trailing.Length + 1);

        // Keep the complete code prefix in every damaged frame. Split the UTF-8
        // sequence itself to exercise decoder validation across receive buffers.
        Reject(valid.Slice(0, 2));
        Reject(valid.Slice(0, 4));
        Reject(valid.Slice(0, valid.Length - 1));
        Reject(new(malformed));
        Reject(SplitLastByte(malformed));
        Reject(new(trailing));
        Reject(valid, 1);
        Check(table.Contains(id) && table.ActiveCount == 1 && observer.Completions == 0 &&
            observer.Retries == 0, "invalid frames must not consume a live retry");

        Check(table.DispatchWireUnavailable(id, SplitLastByte(valid.ToArray()), default, Limit),
            "valid segmented response should still claim the request");
        _ = await operation.AsValueTask();
        Reject(new(malformed));
        Check(!table.DispatchWireUnavailable(id, valid, default, Limit) && observer.Completions == 1 &&
            observer.Retries == 1 && table.ActiveCount == 0, "late responses cannot publish a second retry");

        void Reject(ReadOnlySequence<byte> payload, int limit = Limit)
        {
            Check(ProtocolV2PayloadCodec.TryPeekErrorCode(payload, out var code) &&
                code == SharpLinkErrorCode.Unavailable, "fixture must select the unavailable path");
            try
            {
                table.DispatchWireUnavailable(id, payload, ProtocolV2FrameFlags.Error, limit);
                throw new InvalidOperationException("invalid error frame accepted");
            }
            catch (SharpLinkProtocolViolationException error)
            {
                Check(error.Code == SharpLinkErrorCode.ProtocolViolation &&
                    error.Reason == ProtocolViolationReason.MalformedFrame, "wrong violation classification");
            }
        }
    }

    [Test]
    [NotInParallel]
    public void ArmedRetryWithoutAdmissionShouldDispatchWithoutAllocation()
    {
        using var table = PendingRequestTableTestFixture.Create(1);
        var payload = Unavailable();
        var observer = new Observer();
        for (var i = 0; i < 16; ++i)
        {
            var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default,
                CancellationToken.None, out var id, observer);
            // Only measure synchronous dispatch after warming the codec and pending pool.
            var before = GC.GetAllocatedBytesForCurrentThread();
            var dispatched = table.DispatchWireUnavailable(id, payload, ProtocolV2FrameFlags.Error, Limit);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            var result = operation.AsValueTask();
            Check(dispatched && result.IsCompletedSuccessfully && result.GetAwaiter().GetResult() == 0,
                "the retry marker must wake the caller without faulting its operation");
            Check(observer.Last is { Reason: PendingCallCompletionReason.RemoteError, Exception: null } &&
                observer.Completions == i + 1 && observer.Retries == i + 1 && table.ActiveCount == 0,
                "a nonfinal attempt reports one remote failure without materializing it");
            if (i >= 8)
                Check(bytes == 0, $"wire retry dispatch allocated {bytes} bytes");
        }
    }

    [Test]
    public async Task AdmissionAndFinalAttemptShouldRetainTheWireError()
    {
        using var table = PendingRequestTableTestFixture.Create(1);
        var payload = Unavailable();
        var admission = new Observer { RequiresRemoteException = true };
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default,
            CancellationToken.None, out var first, admission);
        Check(table.DispatchWireUnavailable(first, payload, default, Limit), "admitted attempt");
        _ = await operation.AsValueTask();
        Check(admission.Completions == 1 && admission.Retries == 1 &&
            admission.Last.Reason == PendingCallCompletionReason.RemoteError, "admission receives one failure");
        CheckWireError(admission.Last.Exception);

        var final = new Observer { WireRetryIsArmed = false };
        operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default,
            CancellationToken.None, out var second, final);
        Check(!table.DispatchWireUnavailable(first, payload, default, Limit) && table.Contains(second),
            "a duplicate of the earlier attempt cannot take the reused slot");
        Check(table.DispatchWireUnavailable(second, payload, default, Limit), "final attempt");
        var error = await FailureAsync(operation);
        CheckWireError(error);
        Check(ReferenceEquals(error, final.Last.Exception) && final.Completions == 1 && final.Retries == 0 &&
            final.Last.Reason == PendingCallCompletionReason.RemoteError && table.ActiveCount == 0,
            "the caller and observer must share the final error");
    }

    [Test]
    public async Task ElapsedDeadlineShouldBeatArmedUnavailableBeforeTimerCallback()
    {
        var clock = new ManualTimeProvider();
        using var table = PendingRequestTableTestFixture.Create(1, timeProvider: clock);
        var observer = new Observer { RequiresRemoteException = true };
        var timeout = TimeSpan.FromSeconds(1);
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(timeout, clock), CancellationToken.None, out var id, observer);
        clock.AdvanceWithoutRunningTimers(timeout);
        Check(table.DispatchWireUnavailable(id, Unavailable(), default, Limit), "wire dispatch owns arbitration");
        var failure = await FailureAsync(operation);
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(failure.Code == SharpLinkErrorCode.DeadlineExceeded && failure.DetailCode == 0 &&
            ReferenceEquals(failure, observer.Last.Exception) &&
            observer.Last.Reason == PendingCallCompletionReason.DeadlineExceeded &&
            observer.Completions == 1 && observer.Retries == 0 && table.ActiveCount == 0,
            "the expired request must complete once with the local deadline");
    }

    [Test]
    public async Task CancellationDuringWireClaimMustNotRetireTheNextAttempt()
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new ClaimClock();
        using var table = PendingRequestTableTestFixture.Create(1, timeProvider: clock);
        var observer = new Observer();
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary,
            RpcDeadline.Create(TimeSpan.FromMinutes(1), clock), cancellation.Token, out var first, observer);
        var payload = Unavailable();

        // Time is sampled under the completion gate. Request cancellation here so
        // the callback can contend for that gate while the wire response owns it.
        Task? callbacks = null;
        clock.OnNextTimestamp = () => callbacks = cancellation.CancelAsync();
        var dispatch = Task.Run(() => table.DispatchWireUnavailable(first, payload, default, Limit));
        Check(await dispatch.WaitAsync(TimeSpan.FromSeconds(5)) && cancellation.IsCancellationRequested,
            "the response already inside the completion gate wins");
        _ = await operation.AsValueTask();
        Check(observer.Completions == 1 && observer.Retries == 1 &&
            observer.Last.Reason == PendingCallCompletionReason.RemoteError && table.ActiveCount == 0,
            "the first attempt has exactly one terminal notification");

        var final = new Observer { WireRetryIsArmed = false };
        var next = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default,
            CancellationToken.None, out var second, final);
        await callbacks!.WaitAsync(TimeSpan.FromSeconds(5));
        Check(table.Contains(second) && final.Completions == 0 && !table.Contains(first),
            "a delayed cancellation cannot claim the next registration");
        Check(table.DispatchWireUnavailable(second, payload, default, Limit), "the final response wins its own slot");
        CheckWireError(await FailureAsync(next));
        Check(final.Completions == 1 && final.Retries == 0 && table.ActiveCount == 0, "one final notification");
    }

    private sealed class ClaimClock : TimeProvider
    {
        internal Action? OnNextTimestamp;

        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref OnNextTimestamp, null)?.Invoke();
            return base.GetTimestamp();
        }
    }

    private static ReadOnlySequence<byte> Unavailable()
    {
        var writer = new ArrayBufferWriter<byte>();
        ProtocolV2PayloadCodec.WriteError(writer, SharpLinkErrorCode.Unavailable, Detail, Message, Limit, out _);
        return new(writer.WrittenMemory);
    }

    private static ReadOnlySequence<byte> SplitLastByte(byte[] bytes)
    {
        var first = new Segment(bytes.AsMemory(0, bytes.Length - 1));
        var last = first.Append(bytes.AsMemory(bytes.Length - 1));
        return new(first, 0, last, 1);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        internal Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = Memory.Length };
            Next = next;
            return next;
        }
    }

    private static async Task<SharpLinkException> FailureAsync(RpcRequestOperation<int> operation)
    {
        try { _ = await operation.AsValueTask(); }
        catch (SharpLinkException error) { return error; }
        throw new InvalidOperationException("expected a terminal failure");
    }

    private static void CheckWireError(Exception? error)
        => Check(error is SharpLinkException { Code: SharpLinkErrorCode.Unavailable, DetailCode: Detail, Message: Message },
            "lost remote exception details");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Observer : IPendingCallCompletionObserver, IBuiltinWireRetryObserver
    {
        public bool WireRetryIsArmed { get; init; } = true;
        public bool RequiresRemoteException { get; init; }
        internal PendingCallCompletion Last { get; private set; }
        internal int Completions { get; private set; }
        internal int Retries { get; private set; }

        public void OnResponseObserved() { }

        public void OnPendingCallCompleted(in PendingCallCompletion completion)
        {
            Last = completion;
            Completions++;
        }

        public void MarkReportedWireRetry() => Retries++;
    }
}
