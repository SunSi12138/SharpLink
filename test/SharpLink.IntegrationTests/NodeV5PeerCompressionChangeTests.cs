namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private static long ReturnedPreference(string writer, long revision)
    {
        ChangeJournal.Current?.Step(writer, new { revision });
        return revision;
    }

    [Test, MatrixDataSource]
    public Task PeerPreferenceChecksStopCancellationAndRevisionBeforeSending(
        [Matrix(false, true)] bool reverse, [Matrix("before", "timer")] string phase,
        [Matrix("stop", "cancel", "replay", "writer")] string interruption)
        => RunPreferenceCaseAsync(reverse, async test =>
        {
            using var caller = new CancellationTokenSource();
            var peer = test.Peer;
            var ct = test.Guard;
            var early = phase == "before";
            Task? stopping = null;

            async Task InterruptAsync()
            {
                ChangeJournal.Current?.Step("interrupt", new { phase, interruption, test.Wire.Requests, peer.State });
                if (interruption == "stop")
                {
                    stopping = test.StopAsync();
                    if (early) await test.CheckStoppedAsync(stopping);
                }
                else if (interruption == "cancel") await caller.CancelAsync();
                else if (interruption == "replay")
                    Check((await test.ReplayAsync(1, true)).SequenceEqual(I64(1)), "The same-number writer failed.");
                else
                    Check(ReturnedPreference("writerBRevision", await peer.SetResponseCompressionAsync(true, ct)) == (early ? 1 : 2),
                        "The competing public writer did not receive its own revision.");
                ChangeJournal.Current?.Step("eventResult", new
                {
                    interruption,
                    test.Wire.Requests,
                    caller.IsCancellationRequested,
                    stopCompleted = stopping?.IsCompleted
                });
            }

            if (early) await InterruptAsync();
            var pending = early ? peer.SetResponseCompressionAsync(false, caller.Token).AsTask()
                : await test.InterruptAsync(false, caller.Token, InterruptAsync);

            if (stopping != null)
            {
                await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                    error => error.Code == SharpLinkErrorCode.Unavailable);
                await test.CheckStoppedAsync(stopping);
                Check(test.Wire.Requests == 0, "A stopped session sent the pending preference.");
            }
            else if (interruption == "cancel")
            {
                await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                    error => error.CancellationToken == caller.Token);
                Check(test.Wire.Requests == 0 && peer.IsActive, "Cancellation sent a preference or closed the session.");
                await using var original = test.Download(1);
                await test.ReadAsync(original, true);
                Check(!await original.MoveNextAsync(), "The original download did not terminate.");
                long next = early ? 1 : 2;
                Check(ReturnedPreference("nextRevision", await peer.SetResponseCompressionAsync(false, ct)) == next,
                    "Cancellation allocated a number before entry or reused an issued number.");
                await test.CheckPreferenceAsync(next, false);
            }
            else if (interruption == "replay")
            {
                await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                    error => error.Code == SharpLinkErrorCode.ProtocolViolation);
                Check(test.Wire.Requests == 2, "A same-number collision retried the preference.");
                await test.CheckPreferenceAsync(1, true);
            }
            else
            {
                // Before entry A gets 2. At the timer A already owns 1 and
                // must acknowledge the overtaking 2 without changing its value.
                Check(ReturnedPreference("writerARevision", await pending.WaitAsync(ct)) == 2 && test.Wire.Requests == 2,
                    "The public writers did not acknowledge the effective revision.");
                await test.CheckPreferenceAsync(2, !early);
            }
            ChangeJournal.Current?.Step("writerA", new { pending.Status, caller.IsCancellationRequested });
        });

    [Test, MatrixDataSource]
    public Task PeerPreferenceKeepsTheAcknowledgedResultAndExistingDownload(
        [Matrix(false, true)] bool reverse, [Matrix("acknowledged", "stream")] string phase,
        [Matrix("stop", "cancel", "replay", "writer")] string interruption)
        => RunPreferenceCaseAsync(reverse, async test =>
        {
            using var caller = new CancellationTokenSource();
            var peer = test.Peer;
            var ct = test.Guard;
            Task? stopping = null;
            await using var old = phase == "stream" ? test.Download(3) : null;
            if (old != null) await test.ReadAsync(old, true);

            async Task InterruptAsync()
            {
                ChangeJournal.Current?.Step("interrupt", new { phase, interruption, test.Wire.Requests, peer.State });
                if (interruption == "stop")
                {
                    stopping = test.StopAsync();
                    await test.Wire.GoAway.Task.WaitAsync(ct);
                    Check(!stopping.IsCompleted && peer.State == PeerSessionState.Draining,
                        "Stop passed an outstanding control or a credit-blocked stream.");
                }
                else if (interruption == "cancel") await caller.CancelAsync();
                else if (interruption == "replay")
                    await ExpectAsync<SharpLinkException>(() => test.ReplayAsync(1, true),
                        error => error.Code == SharpLinkErrorCode.ProtocolViolation);
                else
                    Check(ReturnedPreference("writerBRevision", await peer.SetResponseCompressionAsync(true, ct)) == 2,
                        "The later public writer did not receive revision 2.");
                ChangeJournal.Current?.Step("eventResult", new
                {
                    interruption,
                    test.Wire.Requests,
                    caller.IsCancellationRequested,
                    stopCompleted = stopping?.IsCompleted
                });
            }

            Task<long> pending;
            if (old == null) pending = await test.InterruptAsync(true, caller.Token, InterruptAsync);
            else
            {
                pending = peer.SetResponseCompressionAsync(false, caller.Token).AsTask();
                Check(await pending.WaitAsync(ct) == 1, "The old download blocked the preference reply.");
                await using var raw = test.Download(1);
                await test.ReadAsync(raw, false);
                Check(!await raw.MoveNextAsync(), "The raw probe did not terminate.");
                await InterruptAsync();
            }

            Check(ReturnedPreference("writerARevision", await pending.WaitAsync(ct)) == 1,
                "A later event replaced or lost the original acknowledgement.");
            ChangeJournal.Current?.Step("writerA", new { pending.Status, caller.IsCancellationRequested });
            if (stopping == null)
            {
                bool updated = interruption == "writer";
                await test.CheckPreferenceAsync(updated ? 2 : 1, updated);
            }
            if (old != null)
            {
                await test.ReadAsync(old, true);
                await test.ReadAsync(old, true);
                Check(!await old.MoveNextAsync(), "The old download crossed its terminal.");
                ChangeJournal.Current?.Step("streamEnded", new { peer.State, peer.ReservedStreamBytes });
            }
            if (stopping != null) await test.CheckStoppedAsync(stopping);
        });

    [Test, MatrixDataSource]
    public Task PeerPreferenceDistinguishesAnInFlightControlFromLocalAcknowledgement(
        [Matrix(false, true)] bool reverse, [Matrix(false, true)] bool holdReply,
        [Matrix("stop", "cancel")] string interruption)
        => RunPreferenceCaseAsync(reverse, async test =>
        {
            using var caller = new CancellationTokenSource();
            var ct = test.Guard;
            var wire = test.Wire;
            wire.HoldReply = holdReply;
            var pending = test.Peer.SetResponseCompressionAsync(false, caller.Token).AsTask();
            Task? stopping = null;
            try
            {
                await wire.Held.Task.WaitAsync(ct);
                Check(!pending.IsCompleted && wire.Requests == 1 && wire.Reply.Task.IsCompleted == holdReply,
                    "The request or acknowledgement crossed the wire barrier.");
                ChangeJournal.Current?.Step("interrupt", new
                {
                    interruption,
                    holdReply,
                    wire.Requests,
                    reply = wire.Reply.Task.IsCompleted,
                    pending.IsCompleted
                });
                if (interruption == "stop")
                {
                    // The endpoint whose writer is free can put GoAway on
                    // the wire before we admit the held request or reply.
                    stopping = test.StopAsync(remote: !holdReply);
                    await wire.GoAway.Task.WaitAsync(ct);
                    Check(!pending.IsCompleted && !stopping.IsCompleted, "Stop abandoned the pending control.");
                }
                else
                {
                    await caller.CancelAsync();
                    await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                        error => error.CancellationToken == caller.Token);
                }
            }
            finally
            {
                ChangeJournal.Current?.Step("resumeWire", new
                {
                    pending.Status,
                    caller.IsCancellationRequested,
                    goAway = wire.GoAway.Task.IsCompleted,
                    stopCompleted = stopping?.IsCompleted
                });
                wire.Resume.TrySetResult();
            }

            if (stopping != null && !holdReply)
            {
                await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                    error => error.Code == SharpLinkErrorCode.Unavailable);
                var rejection = await wire.Reply.Task.WaitAsync(ct);
                byte[] expected = [6, 0, .. I32(8), .. I32((int)SharpLinkErrorCode.Unavailable), .. I32(0)];
                Check(rejection.SequenceEqual(expected),
                    "The stopped remote accepted a delayed preference.");
            }
            else
            {
                var reply = await wire.Reply.Task.WaitAsync(ct);
                byte[] expected = [6, 0, .. I32(16), .. I64(0), .. I64(1)];
                Check(reply.SequenceEqual(expected),
                    "The remote did not acknowledge the submitted revision.");
                if (stopping != null)
                    Check(ReturnedPreference("writerARevision", await pending.WaitAsync(ct)) == 1,
                        "Draining discarded an accepted preference reply.");
                else
                {
                    // Logical cancellation cannot withdraw bytes already submitted.
                    // The next call observes the remote effect despite the lost wait.
                    await test.CheckPreferenceAsync(1, false);
                    Check(pending.IsCanceled &&
                        ReturnedPreference("nextRevision", await test.Peer.SetResponseCompressionAsync(true, ct)) == 2,
                        "A late reply completed the cancelled waiter or consumed another transaction.");
                    await test.CheckPreferenceAsync(2, true);
                }
            }
            if (stopping != null) await test.CheckStoppedAsync(stopping, remote: !holdReply);
            ChangeJournal.Current?.Step("writerA", new { pending.Status, caller.IsCancellationRequested });
        });
}
