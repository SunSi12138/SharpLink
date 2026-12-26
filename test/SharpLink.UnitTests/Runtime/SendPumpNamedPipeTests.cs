using System.Linq;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using System.Reflection;
using System.Threading.Tasks.Sources;
using static SharpLink.UnitTests.Runtime.SendPumpPooledFlushTests;

namespace SharpLink.UnitTests.Runtime;

public class SendPumpNamedPipeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);
    private const ValueTaskSourceOnCompletedFlags Flow = ValueTaskSourceOnCompletedFlags.FlowExecutionContext;

    [Test]
    [Arguments("sync")]
    [Arguments("early")]
    [Arguments("inline")]
    [Arguments("held")]
    public async Task BatchMustFlowObserverStateButNotLeakIt(string mode)
    {
        await VerifyObserverTrace(mode, namedPipe: false);
        await VerifyObserverTrace(mode, namedPipe: true);
    }

    private static async Task VerifyObserverTrace(string mode, bool namedPipe)
    {
        var ambient = new AsyncLocal<string?> { Value = "initial" };
        var trace = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name is "sharplink.transport.bytes.sent" or "sharplink.send.queue.bytes")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((i, delta, _, _) =>
        {
            if (ambient.Value == null) return;
            if (i.Name == "sharplink.transport.bytes.sent")
            {
                trace.Add($"meter:{ambient.Value}");
                ambient.Value = "sent";
            }
            else if (delta < 0)
            {
                trace.Add($"credit:{ambient.Value}");
                ambient.Value = "returned";
            }
        });
        listener.Start();
        var ops = new[] { new Operation(mode), new Operation(mode) };
        await using var test = new Harness(ops, owner =>
        {
            trace.Add($"return:{ambient.Value}");
            ambient.Value = "owner";
        }, namedPipe: namedPipe);
        for (int i = 0; i != 2; ++i)
        {
            var op = ops[i];
            var frame = CreateFrame(false, (ulong)i + 1);
            test.Session.SendPacket(frame);
            if (mode == "held")
            {
                await op.Registered.Task.WaitAsync(Limit);
                Check(frame.ReturnCount == 0 && test.Session.QueuedSendBytes == frame.WrittenCount, "early release");
                op.Finish();
            }
            await Until(() => frame.ReturnCount == 1 && test.Session.HasPendingSendPumpIdleWait);
            Check(op.Named == namedPipe && op.Read == 1 && op.Token == test.Session.LifetimeToken, "wrong path/token/consumption");
            Check(mode == "sync" ? op.Flags == null : op.Flags == (namedPipe ? Flow : ValueTaskSourceOnCompletedFlags.None), "wrong flow flags");
            Check(ambient.Value == "initial" && test.Session.QueuedSendBytes == 0, "caller leak or lost credit");
        }
        Check(trace.SequenceEqual(Enumerable.Repeat(new[] { "meter:initial", "return:sent", "credit:owner" }, 2)
            .SelectMany(x => x)), string.Join(",", trace));
    }

    [Test]
    public async Task InlinePublicationMustNotRentFrameUntilBothSidesHaveExited()
    {
        var ops = new[] { new Operation("held"), new Operation("held"), new Operation("held") };
        // The first wakeup leaves the pump's context only after RunAsync has
        // registered on the new frame. No sleep or reflection into BCL internals.
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marker = new AsyncLocal<bool>(change =>
        {
            if (change.ThreadContextChanged && change.PreviousValue && !change.CurrentValue &&
                ops[0].ThreadId == Environment.CurrentManagedThreadId)
                attached.TrySetResult();
        });
        marker.Value = true;
        await using var test = new Harness(ops);
        marker.Value = false;
        var a = CreateFrame(false, 1);
        var b = CreateFrame(false, 2);
        var c = CreateFrame(false, 3);
        test.Session.SendPacket(a);
        await ops[0].Registered.Task.WaitAsync(Limit);
        test.Session.SendPacket(b);
        await attached.Task.WaitAsync(Limit);
        ops[0].Finish();
        await ops[1].Registered.Task.WaitAsync(Limit);
        Check(a.ReturnCount == 1 && b.ReturnCount == 0 && ops[1].Nested && ops[1].Fallback &&
              ops[1].Flags == ValueTaskSourceOnCompletedFlags.None, "recursive rent inside publication");
        ops[1].Finish();
        await Until(() => b.ReturnCount == 1 && test.Session.HasPendingSendPumpIdleWait);
        test.Session.SendPacket(c);
        await ops[2].Registered.Task.WaitAsync(Limit);
        Check(ops[2].Named && ops[2].Flags == Flow && ReferenceEquals(ops[2].Frame, ops[0].Frame) && ops[0].Frame != null, "frame not restored");
        ops[2].Finish();
        await Until(() => c.ReturnCount == 1 && test.Session.HasPendingSendPumpIdleWait);
        Check(test.Session.QueuedSendBytes == 0 && ops.All(x => x.Read == 1), "consumption mismatch");
    }

    [Test]
    [Arguments("fault")]
    [Arguments("cancel-result")]
    [Arguments("closed")]
    [Arguments("cancel-token")]
    [Arguments("sync-throw")]
    public async Task TerminalFlushMustConsumeOnlyPendingAndDrainQueue(string outcome)
    {
        var op = new Operation(outcome == "sync-throw" ? outcome : "held");
        var ambient = new AsyncLocal<string?> { Value = "pump" };
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "sharplink.transport.bytes.sent") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            if (ambient.Value != null) ambient.Value = "sent";
        });
        listener.Start();
        var trace = new List<string?>();
        await using var test = new Harness([op], _ =>
        {
            trace.Add(ambient.Value);
            ambient.Value = "terminal";
        });
        var session = test.Session;
        var a = CreateFrame(false, 1);
        var b = outcome == "sync-throw" ? null : CreateFrame(false, 2);
        session.SendPacket(a);
        Task? dispose = null;
        if (b != null)
        {
            await op.Registered.Task.WaitAsync(Limit);
            session.SendPacket(b);
            Check(op.Flags == Flow && op.Token == session.LifetimeToken, "not named pipe");
            if (outcome == "cancel-token")
            {
                dispose = session.DisposeAsync().AsTask();
                Check(op.Token.IsCancellationRequested && !dispose.IsCompleted &&
                      a.ReturnCount == 0 && b.ReturnCount == 0, "logical cancel released physical owners");
                op.Fail(new OperationCanceledException(op.Token));
            }
            else if (outcome == "fault") op.Fail(new IOException("flush error"));
            else op.Finish(new FlushResult(outcome == "cancel-result", outcome == "closed"));
        }
        await Until(() => a.ReturnCount != 0 && b?.ReturnCount != 0);
        await (dispose ?? session.DisposeAsync().AsTask()).WaitAsync(Limit);
        Check(op.Named && op.Read == (outcome == "sync-throw" ? 0 : 1) && test.Writer.Count == 1 &&
              a.ReturnCount == 1 && (b == null || b.ReturnCount == 1) && session.QueuedSendBytes == 0, "not once");
        Check(ambient.Value == "pump" && trace[0] == "pump", "failed batch contaminated terminal drain");
        if (outcome == "closed")
        {
            var actual = session.PublishedFailure ?? throw new Exception("no fault");
            Check(SendPumpUnobservedTaskTests.IsFlushFault(new AggregateException(actual)),
                "missed frame " + actual.StackTrace);
            try { throw new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Transport output completed."); }
            catch (SharpLinkException unrelated)
            {
                Check(!SendPumpUnobservedTaskTests.IsFlushFault(new AggregateException(unrelated)),
                    "false positive");
            }
            Check(await SendPumpUnobservedTaskTests.CountUnobservedFlushFaultsAsync() == 0,
                "unobserved flush fault");
        }
    }

    [Test]
    public async Task CleanupFailureMustOnlyDrainUntouchedSuffix()
    {
        var sentinelOp = new Operation("held");
        var batchOp = new Operation("held");
        // A progress frame holds the single pump reader inside FlushAndReleaseAsync (leaving
        // NamedPipeFlush idle) so all three normal frames enqueue deterministically before one batch.
        var sentinelFrame = CreateFrame(progress: true, 100);
        var owners = Enumerable.Range(1, 3).Select(i => CreateFrame(false, (ulong)i)).ToArray();
        var error = new InvalidOperationException("second owner return failed");
        await using var test = new Harness([sentinelOp, batchOp], owner =>
        {
            if (ReferenceEquals(owner, owners[1])) throw error;
        });
        var session = test.Session;
        var bytes = owners.Sum(x => x.WrittenCount);

        session.SendPacket(sentinelFrame);
        await sentinelOp.Registered.Task.WaitAsync(Limit);
        var bytesAfterSentinel = Volatile.Read(ref test.Writer.Bytes);
        foreach (var frame in owners) session.SendPacket(frame);

        sentinelOp.Finish();
        await batchOp.Registered.Task.WaitAsync(Limit);
        Check(batchOp.Named && batchOp.Flags == Flow &&
              Volatile.Read(ref test.Writer.Bytes) - bytesAfterSentinel == bytes,
            "need three owners in named batch");
        batchOp.Finish();
        try { await session.DisposeAsync().AsTask().WaitAsync(Limit); throw new Exception("lost owner exception"); }
        catch (Exception e) when (ReferenceEquals(e, error)) { test.Disposed = true; }
        Check(session.QueuedSendBytes == 0 && sentinelFrame.ReturnCount == 1 &&
              owners.All(x => x.ReturnCount == 1) && sentinelOp.Read == 1 && batchOp.Read == 1,
            "terminal cleanup revisited the prefix or lost the suffix");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!ready()) await Task.Delay(1, timeout.Token);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SharpLinkRuntimeContext _context = new SharpLinkRuntimeContextBuilder()
            .Build(includeGeneratedAssemblyCatalog: false);
        private readonly Pipe _input = new();
        internal readonly RpcSession Session;
        internal readonly Writer Writer;
        internal bool Disposed;
        internal Harness(Operation[] ops, Action<IRpcByteBufferWriter>? onReturn = null, bool timed = false, bool namedPipe = true)
        {
            Writer = new Writer(ops);
            Session = RpcSessionTestFixture.CreateSessionOverTestTransport("np-frame-test", _input.Reader, Writer,
                RpcSessionTestFixture.ClientOptions(_context));
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var slot = typeof(RpcSession).GetField("_pump", flags)!;
            var policy = RpcSessionFlushPolicyState.Create(
                timed ? new RpcSessionFlushOptions(1024 * 1024, TimeSpan.FromSeconds(60)) : null,
                SharpLinkPerformanceProfile.Balanced);
            Action<IRpcByteBufferWriter> giveBack = owner =>
            {
                _context.Buffers.Return(owner);
                onReturn?.Invoke(owner);
            };
            var failed = typeof(RpcSession).GetMethod("FaultAfterSendPumpFailure", flags)!
                .CreateDelegate<Func<Exception, bool>>(Session);
            // Force the private selector for controlled writer orderings without
            // giving custom transports a runtime switch into the named path.
            var pump = Activator.CreateInstance(slot.FieldType, Writer, namedPipe, policy, 1024 * 1024,
                TimeProvider.System, Session.LifetimeToken, giveBack, failed);
            slot.SetValue(Session, pump);
        }

        public async ValueTask DisposeAsync()
        {
            Writer.Abort();
            if (!Disposed) await Session.DisposeAsync().AsTask().WaitAsync(Limit);
            await _input.Writer.CompleteAsync();
            _context.Dispose();
        }
    }

    private sealed class Writer(Operation[] ops) : PipeWriter
    {
        private readonly byte[] _buffer = new byte[4096];
        internal int Bytes;
        internal int Count;
        public override void Advance(int bytes) => Interlocked.Add(ref Bytes, bytes);
        public override Memory<byte> GetMemory(int sizeHint = 0) => _buffer;
        public override Span<byte> GetSpan(int sizeHint = 0) => _buffer;
        public override void CancelPendingFlush() { }
        public override void Complete(Exception? error = null) { }
        internal void Abort() { foreach (var op in ops) op.Abort(); }
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            => ops[Count++].Start(cancellationToken);
    }

    private sealed class Operation(string mode) : IValueTaskSource<FlushResult>
    {
        private ManualResetValueTaskSourceCore<FlushResult> _core;
        private int _published;
        internal readonly TaskCompletionSource Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Read;
        internal CancellationToken Token;
        internal ValueTaskSourceOnCompletedFlags? Flags;
        internal bool Named;
        internal bool Nested;
        internal object? Frame;
        internal int ThreadId;
        internal bool Fallback;
        internal ValueTask<FlushResult> Start(CancellationToken token)
        {
            ThreadId = Environment.CurrentManagedThreadId;
            var stack = Environment.StackTrace;
            Fallback = stack.Contains("FlushAndReleaseAsync");
            Named = stack.Contains("NamedPipeFlush.System.Runtime.CompilerServices.IAsyncStateMachine.MoveNext") ||
                stack.Contains("NamedPipeFlush.Begin");
            Nested = stack.Contains("NamedPipeFlush.Publish");
            Token = token;
            if (mode == "sync-throw") throw new IOException("before return");
            if (mode == "sync") Finish();
            return new ValueTask<FlushResult>(this, _core.Version);
        }

        internal void Finish(FlushResult result = default)
        {
            Check(Interlocked.Exchange(ref _published, 1) == 0, "published twice");
            _core.SetResult(result);
        }
        internal void Fail(Exception e)
        {
            Check(Interlocked.Exchange(ref _published, 1) == 0, "published twice");
            _core.SetException(e);
        }
        internal void Abort()
        {
            if (Interlocked.Exchange(ref _published, 1) == 0)
                _core.SetResult(new FlushResult(true, false));
        }
        public FlushResult GetResult(short token)
        {
            Interlocked.Increment(ref Read);
            return _core.GetResult(token);
        }
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            Flags = flags;
            Frame = (state as Action)?.Target;
            if (mode == "early") Finish();
            _core.OnCompleted(continuation, state, token, flags);
            if (mode == "inline") Finish();
            Registered.TrySetResult();
        }
    }
}
