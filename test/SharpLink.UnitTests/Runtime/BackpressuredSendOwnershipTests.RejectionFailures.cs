namespace SharpLink.UnitTests.Runtime;

public sealed partial class BackpressuredSendOwnershipTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AsyncStopBeforeOrAfterReservePreservesWriterFailure(bool afterReserve)
    {
        await using var fixture = new Fixture();
        fixture.Output.Release();
        await fixture.Session.SendPacketAndFlushAsync(fixture.Frame(1, 32)).AsTask().WaitAsync(Timeout);
        var packet = new ReturnGateWriter(throwOnReturn: true);
        packet.ReleaseReturn();
        fixture.WriteFrame(packet, 2, 32);
        var pump = Pump(fixture.Session);
        void Stop() => pump.GetType().GetMethod("Stop")!.Invoke(pump, null);
        var scope = new AsyncLocal<bool> { Value = afterReserve };
        using var listener = ListenForReservation(scope, Stop);
        if (!afterReserve)
            Stop();
        var send = fixture.Session.SendPacketAndFlushAsync(packet);
        Ensure(send.IsFaulted && IsClosedWithCleanup(await FailureAsync(send.AsTask()), packet),
            "the rejected flush must retain the closed transport and writer failures in order");
        Ensure(packet.ReturnCount == 1 && fixture.Session.QueuedSendBytes == 0,
            "a stopped producer must return the frame and release any reservation once");
    }

    private static bool IsClosedWithCleanup(Exception? failure, ReturnGateWriter packet)
        => failure is AggregateException
           { InnerExceptions: [SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed }, var cleanup] }
           && ReferenceEquals(cleanup, packet.ReturnFailure);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReservationFaultAndWriterFailurePreservePublishedTerminal(bool flush)
    {
        await using var fixture = new Fixture();
        fixture.Output.Release();
        var packet = new ReturnGateWriter(throwOnReturn: true);
        packet.ReleaseReturn();
        fixture.WriteFrame(packet, 1, 32);
        var terminal = new SharpLinkException(SharpLinkErrorCode.DataLoss, "fault during reservation");
        var scope = new AsyncLocal<bool> { Value = true };
        using var listener = ListenForReservation(scope, () => fixture.Session.NotifyDisconnected(terminal));
        Exception? failure = null;
        try
        {
            if (flush)
                await fixture.Session.SendPacketAndFlushAsync(packet).AsTask().WaitAsync(Timeout);
            else
                fixture.Session.SendPacket(packet);
        }
        catch (Exception error) { failure = error; }

        EnsurePublishedTerminalWithCleanup(fixture, failure, terminal, packet);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingFaultAndWriterFailurePreservePublishedTerminal(bool duringReserve)
    {
        var scope = new AsyncLocal<bool> { Value = duringReserve };
        await using var fixture = new Fixture();
        fixture.Session.SendPacket(fixture.Frame(1, 800));
        scope.Value = false;
        await fixture.Output.FirstFlushEntered.Task.WaitAsync(Timeout);
        var packet = new ReturnGateWriter(throwOnReturn: true);
        packet.ReleaseReturn();
        fixture.WriteFrame(packet, 2, 800);
        var send = fixture.Session.SendPacketWithBackpressureAsync(packet).AsTask();
        var drain = fixture.Session.CaptureBackpressuredSendDrain();
        Ensure(!drain.IsCompleted, "the second frame must be waiting for capacity");

        var terminal = new SharpLinkException(SharpLinkErrorCode.DataLoss, "fault while waiting");
        using var listener = ListenForReservation(scope, () => fixture.Session.NotifyDisconnected(terminal));
        if (!duringReserve)
            fixture.Session.NotifyDisconnected(terminal);
        fixture.Output.Release();
        var failure = await FailureAsync(send);
        await drain.WaitAsync(Timeout);
        await fixture.Session.DisposeAsync().AsTask().WaitAsync(Timeout);
        EnsurePublishedTerminalWithCleanup(fixture, failure, terminal, packet);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OutputFaultReachesCapacityWaiterBeforeWriterCleanup(bool throwOnReturn)
    {
        await using var fixture = new Fixture();
        var opening = fixture.Session.SendPacketAndFlushAsync(fixture.Frame(1, 800)).AsTask();
        await fixture.Output.FirstFlushEntered.Task.WaitAsync(Timeout);
        var packet = new ReturnGateWriter(throwOnReturn);
        packet.ReleaseReturn();
        fixture.WriteFrame(packet, 2, 800);
        var send = fixture.Session.SendPacketWithBackpressureAsync(packet).AsTask();
        var drain = fixture.Session.CaptureBackpressuredSendDrain();
        Ensure(!drain.IsCompleted, "the second frame must be waiting for capacity");

        var joined = false;
        fixture.Session.OnDisconnected += _ => joined = drain.Wait(Timeout);
        fixture.Output.FailOnRelease = true;
        fixture.Output.Release();
        var terminal = await FailureAsync(opening);
        var failure = await FailureAsync(send);
        await drain.WaitAsync(Timeout);
        Ensure(joined, "a disconnect callback must be able to join capacity cleanup");
        Ensure(terminal is SharpLinkException { InnerException: IOException } &&
               ReferenceEquals(terminal, fixture.Session.PublishedFailure),
            "the failing flush must publish its transport error");
        if (throwOnReturn)
            EnsurePublishedTerminalWithCleanup(fixture, failure, (SharpLinkException)terminal!, packet);
        else
            Ensure(ReferenceEquals(failure, terminal) && packet.ReturnCount == 1 && fixture.Session.QueuedSendBytes == 0,
                "the capacity waiter must see the same fault as the failing flush and return its writer once");
    }

    [Test]
    public async Task ShutdownRejectsCapacityWaiterBeforeDisconnectCallbackReleasesOutput()
    {
        await using var fixture = new Fixture();
        var opening = fixture.Session.SendPacketAndFlushAsync(fixture.Frame(1, 800)).AsTask();
        await fixture.Output.FirstFlushEntered.Task.WaitAsync(Timeout);
        var packet = new ReturnGateWriter();
        packet.ReleaseReturn();
        fixture.WriteFrame(packet, 2, 800);
        var send = fixture.Session.SendPacketWithBackpressureAsync(packet).AsTask();
        var drain = fixture.Session.CaptureBackpressuredSendDrain();
        Ensure(!drain.IsCompleted, "the second frame must be waiting for capacity");

        Exception? terminal = null;
        var joined = false;
        fixture.Session.OnDisconnected += error =>
        {
            terminal = error;
            fixture.Output.Release();
            joined = drain.Wait(Timeout);
        };
        fixture.Session.BeginShutdown();
        await opening.WaitAsync(Timeout);
        var failure = await FailureAsync(send);
        Ensure(joined && terminal is SharpLinkException && ReferenceEquals(terminal, failure),
            "shutdown must reject the waiting send before disconnect cleanup can let it acquire capacity");
        Ensure(packet.ReturnCount == 1 && fixture.Session.QueuedSendBytes == 0 &&
            await fixture.ReadRequestIdsAsync() is [1L],
            "only the originally admitted frame may reach the wire");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReadFaultRejectsWaitingFramesBeforeLifetimeCallbacks(bool throwOnCancel)
    {
        await using var fixture = new Fixture();
        var session = fixture.Session;
        var opening = session.SendPacketAndFlushAsync(fixture.Frame(1, 800)).AsTask();
        await fixture.Output.FirstFlushEntered.Task.WaitAsync(Timeout);
        var packet = new ReturnGateWriter();
        packet.ReleaseReturn();
        fixture.WriteFrame(packet, 2, 800);
        var send = session.SendPacketWithBackpressureAsync(packet).AsTask();
        var drain = session.CaptureBackpressuredSendDrain();
        Ensure(!drain.IsCompleted, "the held flush must keep the second send waiting");

        var fault = new SharpLinkException(SharpLinkErrorCode.DataLoss, "input failed");
        var callbackFailure = new InvalidOperationException("lifetime callback failed");
        Exception? disconnected = null;
        session.OnDisconnected += error => disconnected = error;
        var joined = false;
        using var registration = session.LifetimeToken.Register(() =>
        {
            // Registered after the flush. Cancellation of that flush cannot be
            // relied on to release its reservation before this callback runs.
            joined = drain.Wait(Timeout);
            if (throwOnCancel)
                throw callbackFailure;
        });
        Exception? observed = null;
        try { session.NotifyDisconnected(fault); }
        catch (AggregateException failure) { observed = failure; }
        finally { fixture.Output.Release(); }

        _ = await FailureAsync(opening);
        var rejection = await FailureAsync(send);
        await drain.WaitAsync(Timeout);
        Ensure(joined && ReferenceEquals(rejection, fault) && ReferenceEquals(disconnected, fault),
            "terminal callbacks must see the waiter drain and the original read fault");
        Ensure(throwOnCancel
                ? observed is AggregateException { InnerExceptions: [var error] } && ReferenceEquals(error, callbackFailure)
                : observed is null,
            "cancellation failures must still reach the notifying caller");
        Ensure(packet.ReturnCount == 1 && session.QueuedSendBytes == 0,
            "read failure must release all reservations and return the rejected writer once");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TerminalCallbackCanJoinDrainInsidePendingReservationMetric(bool shutdown)
    {
        var scope = new AsyncLocal<bool> { Value = true };
        await using var fixture = new Fixture();
        var session = fixture.Session;
        session.SendPacket(fixture.Frame(1, 1000));
        scope.Value = false;
        await fixture.Output.FirstFlushEntered.Task.WaitAsync(Timeout);
        var first = session.SendPacketWithBackpressureAsync(fixture.Frame(2, 240)).AsTask();
        var packet = new ReturnGateWriter(throwOnReturn: true);
        packet.ReleaseReturn();
        fixture.WriteFrame(packet, 3, 260);
        var measured = session.SendPacketWithBackpressureAsync(packet).AsTask();
        var sibling = session.SendPacketWithBackpressureAsync(fixture.Frame(4, 280)).AsTask();
        var drain = session.CaptureBackpressuredSendDrain();
        Ensure(!first.IsCompleted && !measured.IsCompleted && !sibling.IsCompleted && !drain.IsCompleted,
            "all three sends must be waiting for the opening flush");

        var fault = new SharpLinkException(SharpLinkErrorCode.DataLoss, "read fault inside reservation");
        var joined = false;
        Exception? terminal = null;
        session.OnDisconnected += error =>
        {
            terminal = error;
            if (shutdown)
                joined = drain.Wait(Timeout);
        };
        using var registration = session.LifetimeToken.Register(() =>
        {
            if (!shutdown)
                joined = drain.Wait(Timeout);
        });
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = ListenForReservation(scope, () =>
        {
            if (shutdown)
                session.BeginShutdown();
            else
                session.NotifyDisconnected(fault);
            notified.TrySetResult();
        }, ordinal: 2);

        fixture.Output.Release();
        await notified.Task.WaitAsync(Timeout + Timeout);
        Ensure(joined, "a nested terminal callback must be able to join the entire capacity drain");
        await first.WaitAsync(Timeout);
        var failure = await FailureAsync(measured);
        Ensure(terminal is SharpLinkException && (shutdown || ReferenceEquals(terminal, fault)) &&
            failure is AggregateException { InnerExceptions: [var primary, var cleanup] } &&
            ReferenceEquals(primary, terminal) && ReferenceEquals(cleanup, packet.ReturnFailure) &&
            ReferenceEquals(await FailureAsync(sibling), terminal),
            "both the reserved and waiting sends must retain the terminal cause and any cleanup failure");
        await session.DisposeAsync().AsTask().WaitAsync(Timeout);
        Ensure(packet.ReturnCount == 1 && session.QueuedSendBytes == 0,
            "nested failure must release the claimed reservation exactly once");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedFlushedWriterCannotAdmitAWaitingSend(bool throwOnWaiterReturn)
    {
        var fixture = new Fixture();
        var session = fixture.Session;
        var first = new ReturnGateWriter(throwOnReturn: true);
        var second = new ReturnGateWriter(throwOnWaiterReturn);
        first.ReleaseReturn();
        second.ReleaseReturn();
        try
        {
            fixture.WriteFrame(first, 1, 800);
            fixture.WriteFrame(second, 2, 800);
            var sent = session.SendPacketAndFlushAsync(first).AsTask();
            await fixture.Output.FirstFlushEntered.Task.WaitAsync(Timeout);
            var waiting = session.SendPacketWithBackpressureAsync(second).AsTask();
            var drain = session.CaptureBackpressuredSendDrain();
            Ensure(!drain.IsCompleted, "the first frame must still hold capacity");

            fixture.Output.Release();
            await sent.WaitAsync(Timeout);
            var rejection = await FailureAsync(waiting);
            await drain.WaitAsync(Timeout);
            var cleanup = await FailureAsync(session.DisposeAsync().AsTask());
            Ensure(ReferenceEquals(cleanup, first.ReturnFailure) && first.ReturnCount == 1,
                "disposal must surface the first writer failure without repeating its return");
            var terminal = session.PublishedFailure as SharpLinkException;
            Ensure(terminal is not null && ReferenceEquals(terminal.InnerException, first.ReturnFailure),
                "the flushed writer failure must own the first terminal");
            if (throwOnWaiterReturn)
                EnsurePublishedTerminalWithCleanup(fixture, rejection, terminal!, second);
            else
                Ensure(ReferenceEquals(rejection, terminal) && second.ReturnCount == 1,
                    "a waiter must not succeed once returning the flushed writer has failed");
            Ensure(session.QueuedSendBytes == 0, "failed cleanup must discharge both owners");
        }
        finally
        {
            fixture.Output.Release();
            _ = await FailureAsync(fixture.DisposeAsync().AsTask());
        }
    }

    [Test]
    public async Task FailedFlushedWriterSurvivesThrowingCancellationAndTerminalDrain()
    {
        var fixture = new Fixture();
        var session = fixture.Session;
        var first = new ReturnGateWriter(throwOnReturn: true);
        var queued = new ReturnGateWriter(throwOnReturn: true);
        first.ReleaseReturn();
        queued.ReleaseReturn();
        try
        {
            fixture.WriteFrame(first, 1, 800);
            fixture.WriteFrame(queued, 2, 32);
            var sent = session.SendPacketAndFlushAsync(first, session.LifetimeToken);
            await fixture.Output.FirstFlushEntered.Task.WaitAsync(Timeout);
            var suffix = session.SendPacketAndFlushAsync(queued).AsTask();
            var waiting = session.SendPacketWithBackpressureAsync(fixture.Frame(3, 800)).AsTask();
            var drain = session.CaptureBackpressuredSendDrain();
            Ensure(!drain.IsCompleted, "the third frame must wait outside the FIFO");

            var callbackFailure = new InvalidOperationException("lifetime callback failed");
            var settled = false;
            Exception? disconnected = null;
            session.OnDisconnected += error => disconnected = error;
            using var registration = session.LifetimeToken.Register(() =>
            {
                // The suffix cannot complete until the pump returns from this callback.
                settled = sent.IsCompletedSuccessfully && drain.Wait(Timeout);
                throw callbackFailure;
            });

            fixture.Output.Release();
            var suffixFailure = await FailureAsync(suffix);
            await sent.AsTask().WaitAsync(Timeout);
            var rejection = await FailureAsync(waiting);
            var cleanup = await FailureAsync(session.DisposeAsync().AsTask());
            var terminal = session.PublishedFailure;
            Ensure(settled && terminal is SharpLinkException && ReferenceEquals(terminal.InnerException, first.ReturnFailure) &&
                ReferenceEquals(disconnected, terminal) && ReferenceEquals(suffixFailure, terminal) &&
                ReferenceEquals(rejection, terminal),
                "the flushed receipt and waiting send must settle before cancellation without replacing the terminal");
            Ensure(first.ReturnCount == 1 && queued.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "both writers must be returned exactly once even when cancellation throws");
            var failures = (cleanup as AggregateException)?.Flatten().InnerExceptions;
            Ensure(failures is { Count: 3 } && failures.Contains(first.ReturnFailure!) &&
                failures.Contains(callbackFailure) && failures.Contains(queued.ReturnFailure!),
                "disposal must preserve the flushed writer, cancellation and terminal drain failures");
        }
        finally
        {
            fixture.Output.Release();
            _ = await FailureAsync(fixture.DisposeAsync().AsTask());
        }
    }

    [Test]
    public async Task FailedWriterRefundListenerCanStartDisposalWithoutCancelingFlushedReceipt()
    {
        var fixture = new Fixture();
        var session = fixture.Session;
        var first = new ReturnGateWriter(throwOnReturn: true);
        first.ReleaseReturn();
        try
        {
            fixture.WriteFrame(first, 1, 800);
            var scope = new AsyncLocal<bool> { Value = true };
            var sent = session.SendPacketAndFlushAsync(first, session.LifetimeToken);
            scope.Value = false;
            await fixture.Output.FirstFlushEntered.Task.WaitAsync(Timeout);
            var waiting = session.SendPacketWithBackpressureAsync(fixture.Frame(2, 800)).AsTask();
            var drain = session.CaptureBackpressuredSendDrain();
            Ensure(!drain.IsCompleted, "the second frame must still be waiting");

            var settled = false;
            using var registration = session.LifetimeToken.Register(() =>
                settled = sent.IsCompletedSuccessfully && drain.Wait(Timeout));
            var disposal = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = ListenForQueueDelta(scope,
                () => disposal.TrySetResult(session.DisposeAsync().AsTask()), release: true);

            fixture.Output.Release();
            var stopping = await disposal.Task.WaitAsync(Timeout);
            var cleanup = await FailureAsync(stopping);
            await sent.AsTask().WaitAsync(Timeout);
            var rejection = await FailureAsync(waiting);
            Ensure(settled && rejection is SharpLinkException && ReferenceEquals(rejection, session.PublishedFailure) &&
                ReferenceEquals(rejection.InnerException, first.ReturnFailure),
                "a refund listener must observe the flushed receipt and be able to join the rejected send");
            Ensure(ReferenceEquals(cleanup, first.ReturnFailure) && first.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "reentrant disposal must join the original writer failure once");
        }
        finally
        {
            fixture.Output.Release();
            _ = await FailureAsync(fixture.DisposeAsync().AsTask());
        }
    }

    private static void EnsurePublishedTerminalWithCleanup(
        Fixture fixture, Exception? failure, SharpLinkException terminal, ReturnGateWriter packet)
    {
        Ensure(ReferenceEquals(fixture.Session.PublishedFailure, terminal) &&
               failure is AggregateException { InnerExceptions: [var primary, var cleanup] } &&
               ReferenceEquals(primary, terminal) && ReferenceEquals(cleanup, packet.ReturnFailure),
            "the exact published session fault must precede the writer failure");
        Ensure(packet.ReturnCount == 1 && fixture.Session.QueuedSendBytes == 0,
            "the rejected frame must return once and leave no reserved bytes");
    }
}
