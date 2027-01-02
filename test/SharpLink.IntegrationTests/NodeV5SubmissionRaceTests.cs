using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class PausedSubmissionClock(CancellationToken guard, TimeProvider? inner = null) : TimeProvider, IDisposable
    {
        private int _pause;
        private readonly ManualResetEventSlim _release = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm() => Volatile.Write(ref _pause, 1);
        internal void Resume() => _release.Set();
        public override long TimestampFrequency => inner?.TimestampFrequency ?? base.TimestampFrequency;
        public override DateTimeOffset GetUtcNow() => inner?.GetUtcNow() ?? base.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => (inner ?? TimeProvider.System).CreateTimer(callback, state, dueTime, period);

        public override long GetTimestamp()
        {
            // An injected clock can expire the budget after the writer took
            // its sample but before it acts on that still-positive value.
            var sampled = inner?.GetTimestamp();
            // All prepare/selection timestamps have already been read by the
            // caller. The next read refreshes the wire deadline in Prepare.
            if (Interlocked.Exchange(ref _pause, 0) == 1)
            {
                Entered.TrySetResult();
                _release.Wait(guard);
            }
            return sampled ?? base.GetTimestamp();
        }
        public void Dispose() => _release.Dispose();
    }

    [Test]
    [NotInParallel]
    public async Task CancellationBeforeFinalSubmissionDoesNotWriteTheRequest()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        using var clock = new PausedSubmissionClock(ct);
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing)))
            .AllowAnonymous("wire").ConfigureRuntime(builder => builder.UseTimeProvider(clock)).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.CreateProxy<INodeV5Counter>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);

        using var samples = new FailureSamples();
        var attempts = new ConcurrentQueue<string>();
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name == "rpc.attempts")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var fields = tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value);
            attempts.Enqueue($"{value}/{fields["rpc.stage"]}/{fields["rpc.outcome"]}");
        });
        meter.Start();

        // Keep the pump occupied while the caller queues a prepared request.
        await wire.WriteAsync(14, 1, 1, [41]);
        var first = await outgoing.Reader.ReadAtLeastAsync(17, ct);
        var cancelled = proxy.Service.Add(1, caller.Token).AsTask();
        clock.Arm();
        outgoing.Reader.AdvanceTo(first.Buffer.End);
        try
        {
            await clock.Entered.Task.WaitAsync(ct);
            await caller.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => cancelled.WaitAsync(ct),
                error => error.CancellationToken == caller.Token);
            Check(attempts.SequenceEqual(["1/unsent/cancelled"]), "Cancellation was not recorded at withdrawal.");
            CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Cancelled, "Queue", "caller", false,
                submitted: false);
            await wire.WriteAsync(14, 1, 2, [42]);
        }
        finally { clock.Resume(); }

        // An unwithdrawn request would be visible here before this second
        // Pong. A delayed Cancel must not get ahead of a subsequent call.
        (await wire.ReadAsync(15, 1, 2)).End([42]);
        var accepted = proxy.Service.Add(41, ct).AsTask();
        var next = await wire.ReadAsync(4, 0, 1);
        var route = 0x1000001 + contract.Methods.TakeWhile(m => m.Name != "Add").Count();
        next.Request(route);
        next.End(I32(41));
        await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
        Check(await accepted.WaitAsync(ct) == 42 && peer.IsActive, "A withdrawal broke the next request.");
        Check(attempts.SequenceEqual(["1/unsent/cancelled", "1/submitted/ok"]),
            "Writer resumption changed or duplicated the withdrawn attempt.");
    }

    [Test]
    [NotInParallel]
    public async Task InterceptedWithdrawalPrecedesPhysicalCancellationAtSubmission()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        using var clock = new PausedSubmissionClock(ct);
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing)))
            .AllowAnonymous("wire").ConfigureRuntime(builder => builder.UseTimeProvider(clock)).Build();
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
            async (value, context, next) => Forward(await next.InvokeAsync(value), context))], outbound: true);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.CreateProxy<INodeV5Counter>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);

        // Hold the writer on a Pong until the prepared stream is waiting on
        // its request receipt. The next clock sample belongs to Prepare.
        using var samples = new FailureSamples();
        await wire.WriteAsync(14, 1, 1, [41]);
        var first = await outgoing.Reader.ReadAtLeastAsync(17, ct);
        await using var output = proxy.Service.Count(1, caller.Token).GetAsyncEnumerator();
        var pending = output.MoveNextAsync().AsTask();
        var budget = await queued.Task.WaitAsync(ct);
        // Register last so CancelAsync pauses before it notifies the physical
        // call. The budget's independent wait token must still end the pull.
        using var callback = budget.Register(() =>
        {
            blocked.TrySetResult();
            release.Wait(ct);
        });
        clock.Arm();
        outgoing.Reader.AdvanceTo(first.Buffer.End);
        try
        {
            await clock.Entered.Task.WaitAsync(ct);
            caller.Cancel();
            await blocked.Task.WaitAsync(ct);
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                error => error.CancellationToken == caller.Token);
            clock.Resume();
            await ended.Task.WaitAsync(ct);
            var attempt = samples.Attempts.Single();
            Check(Equals(attempt.GetTagItem("rpc.stage"), "unsent") &&
                Equals(attempt.GetTagItem("rpc.outcome"), "cancelled"),
                "The writer classified a withdrawn stream as a failed delivery.");
            CheckFailureEvent(attempt, SharpLinkErrorCode.Cancelled, "Queue", "caller", false, submitted: false);
            CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Cancelled, "Queue", "caller", false, submitted: false);
        }
        finally
        {
            release.Set();
            clock.Resume();
        }

        // No Request, Credit or Cancel should precede the next control reply.
        await wire.WriteAsync(14, 1, 2, [42]);
        (await wire.ReadAsync(15, 1, 2)).End([42]);
        var accepted = proxy.Service.Add(41, ct).AsTask();
        await wire.ReadAsync(4, 0, 1);
        await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
        Check(await accepted.WaitAsync(ct) == 42 && peer.IsActive, "The withdrawn stream consumed a request ID.");

        async IAsyncEnumerable<int> Forward(IAsyncEnumerable<int> source, SharpLinkUnaryCallContext context)
        {
            await using var reader = source.GetAsyncEnumerator(context.CancellationToken);
            var read = reader.MoveNextAsync();
            queued.TrySetResult(context.CancellationToken);
            try { if (await read) yield return reader.Current; }
            finally { ended.TrySetResult(); }
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InterceptedScalarWithdrawsBeforeDelayedBudgetCallbacks(bool expire)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var timers = new OuterBudgetClock();
        using var clock = new PausedSubmissionClock(ct, timers);
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        var limit = TimeSpan.FromSeconds(1);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { CallTimeout = limit })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing)))
            .AllowAnonymous("wire").ConfigureRuntime(builder => builder.UseTimeProvider(clock)).Build();
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>(
            (value, context, next) =>
            {
                var pending = next.InvokeAsync(value);
                queued.TrySetResult(context.CancellationToken);
                return pending;
            })], outbound: true);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.CreateProxy<INodeV5Counter>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);

        using var samples = new FailureSamples();
        await wire.WriteAsync(14, 1, 1, [41]);
        var first = await outgoing.Reader.ReadAtLeastAsync(17, ct);
        timers.Arm();
        var call = proxy.Service.Add(1, caller.Token).AsTask();
        var budget = await queued.Task.WaitAsync(ct);
        using var callback = budget.Register(() =>
        {
            blocked.TrySetResult();
            release.Wait(ct);
        });
        clock.Arm();
        outgoing.Reader.AdvanceTo(first.Buffer.End);
        try
        {
            await clock.Entered.Task.WaitAsync(ct);
            Check(timers.Timers == 2, "Expected independent budget and physical timers.");
            if (expire) timers.Advance(limit);
            else caller.Cancel();
            await blocked.Task.WaitAsync(ct);
            if (expire)
                await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct),
                    error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
            else
                await ExpectAsync<OperationCanceledException>(() => call.WaitAsync(ct),
                    error => error.CancellationToken == caller.Token);

            // Keep propagation blocked through the next transport turn.
            // A late request would precede this Pong and consume ID 1.
            await wire.WriteAsync(14, 1, 2, [42]);
            clock.Resume();
            (await wire.ReadAsync(15, 1, 2)).End([42]);
            var code = expire ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.Cancelled;
            var source = expire ? "deadline" : "caller";
            CheckFailureEvent(samples.Calls.Single(), code, "Queue", source, false, submitted: false);
            var change = await node.ReplaceInterceptorsAsync([], outbound: true);
            // The attempt must finish before the callback exits. The displaced
            // interceptor still owns that callback, even after queue withdrawal.
            var retired = change.Retirement.WaitAsync(ct);
            while (samples.Attempts.Length == 0) await Task.Delay(1, ct);
            CheckFailureEvent(samples.Attempts.Single(), code, "Queue", source, false, submitted: false);
            Check(!retired.IsCompleted && !change.Retirement.ReferencesReleased,
                "The blocked cancellation callback lost its interceptor lease.");
            release.Set();
            await retired;
        }
        finally
        {
            release.Set();
            clock.Resume();
        }

        var accepted = proxy.Service.Add(41, ct).AsTask();
        await wire.ReadAsync(4, 0, 1);
        await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
        Check(await accepted.WaitAsync(ct) == 42 && peer.IsActive, "Withdrawal damaged the next invocation.");
    }

    [Test]
    public async Task RecheckTargetAfterTheSubmissionClockResumes()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = new CancellationTokenSource();
        var ct = guard.Token;
        using var clock = new PausedSubmissionClock(ct);
        var name = "n5-check-target-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", name).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", name).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var target = await client.CreateTargetAsync("all", new(["hub"]), ct);
        await target.WaitForReadyAsync(TimeSpan.FromSeconds(5), ct);
        var peer = target.Current.SelectSessions().Single();
        var contract = client.ResolveContract(typeof(INodeV5Counter)).Contract;
        var routes = await peer.Bind(new(contract.ContractId, default, contract.Methods));
        var choice = new RouteSelection(routes, target, [routes]);
        var pipe = new Pipe();
        var writer = new PeerWriter(pipe.Writer, client.Limits, 1024, clock);
        var attempts = 0;
        var submission = new SubmitFrame(() => { Interlocked.Increment(ref attempts); return true; });
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(10), clock);
        var pending = writer.Send(new(PeerOp.Request, 0, 1, new byte[18]), selection: choice,
            deadline: deadline, submission: submission);
        clock.Arm();
        var pump = Task.Run(() => writer.RunAsync(stop.Token), ct);
        try
        {
            await clock.Entered.Task.WaitAsync(ct);
            await target.RemoveAsync(cancellationToken: ct);
            clock.Resume();
            await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), error => !error.OutcomeUnknown);
            while (writer.ResidentBytes != 0)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            Check(attempts == 0 && !pipe.Reader.TryRead(out _) && writer.ResidentBytes == 0,
                "A removed endpoint was selected after the writer resumed.");
        }
        finally
        {
            clock.Resume();
            await stop.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => pump, _ => true);
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AcknowledgedResponseWinsBeforeLocalRequestFlush(bool expire, bool upload)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var clock = new ManualTimeProvider();
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        var limits = new NodeLimits { MaxCalls = 1, CallTimeout = TimeSpan.FromMilliseconds(500) };
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(limits)
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing)))
            .AllowAnonymous("wire").ConfigureRuntime(builder => builder.UseTimeProvider(clock)).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.CreateProxy<INodeV5Counter>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);

        var pending = upload
            ? proxy.Service.Sum(AsyncEnumerable.Empty<int>(), AsyncEnumerable.Empty<int>(), caller.Token).AsTask()
            : proxy.Service.Add(41, caller.Token).AsTask();
        // The remote side has received every request byte but has not
        // advanced its pipe. The caller's FlushAsync is still pending.
        var length = upload ? 34 : 38;
        var read = await outgoing.Reader.ReadAtLeastAsync(length, ct);
        try
        {
            var bytes = read.Buffer.ToArray();
            Check(bytes.Length == length && bytes[1] == 4 && bytes[2] == 0 &&
                BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)) == 1 &&
                (upload || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(34)) == 41),
                "The peer did not receive the complete, expected request.");
            var processed = peer.SchemaCatalogChanged;
            await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
            await wire.WriteAsync(13, 0, 0, new byte[8]);
            await processed.WaitAsync(ct);
            if (expire) clock.Advance(limits.CallTimeout);
            else await caller.CancelAsync();
            Check(await pending.WaitAsync(ct) == 42, "Cancellation replaced an earlier response.");

            // Logical completion cannot return the pending physical slot.
            await ExpectAsync<SharpLinkException>(() => proxy.Service.Add(0, ct).AsTask(),
                error => error.Code == SharpLinkErrorCode.ResourceExhausted);
        }
        finally { outgoing.Reader.AdvanceTo(read.Buffer.End); }

        // A physical completion must return the slot, without a spurious Cancel.
        await wire.WriteAsync(14, 1, 2, [7]);
        (await wire.ReadAsync(15, 1, 2)).End([7]);
        Task<int> accepted;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            accepted = proxy.Service.Add(40, ct).AsTask();
            if (!accepted.IsFaulted || accepted.Exception?.InnerException is not SharpLinkException
                { Code: SharpLinkErrorCode.ResourceExhausted }) break;
            await Task.Yield();
        }
        var next = await wire.ReadAsync(4, 0, 2);
        var route = 0x1000001 + contract.Methods.TakeWhile(m => m.Name != "Add").Count();
        next.Request(route);
        next.End(I32(40));
        await wire.WriteAsync(5, 0, 2, [.. new byte[8], .. I32(41)]);
        Check(await accepted.WaitAsync(ct) == 41 && peer.IsActive, "The pending request slot leaked.");
    }
}
