using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Server;
using static SharpLink.Benchmarks.RpcFeaturePeer;

namespace SharpLink.Benchmarks;

// Allocation-only, not timed success or a whole-flow estimate. Each process
// includes its IPC, exception path, gate/observer and drain work. No subtraction.
internal sealed partial class RpcNamedControlFeatureRunner
{
    internal const string TerminalPrefix = "terminal:";
    private const string Empty = "control";
    private const string Measured = "terminal";

    private sealed record Sample(long StartAllocatedBytes, long LogicalAllocatedBytes, long DrainedAllocatedBytes);

    internal static object AllocationWitness(string profile, long measured) => new
    {
        terminalMetric = "blocked-to-drain-terminal",
        deadlineMs = profile == Deadline ? DeadlineMs : 0,
        callerToken = profile == Cancel,
        sameSessionReused = true,
        measuredTerminals = measured
    };

    internal static async Task<long> MeasureTerminalsAsync(string profile, IRpcNamedCreditMatrix rpc,
        Stream input, Stream output, RpcSession session, StreamFlowController flow, Func<bool> drained,
        Action renew, List<object> rows)
    {
        var expires = profile == Deadline;
        var requests = new HashSet<long>();
        long measured = 0;
        string[] kinds =
        [
            "cold", "warmup", Empty, Measured, Measured, Measured, Empty,
            Empty, Measured, Measured, Measured, Empty
        ];
        foreach (var kind in kinds)
        {
            renew();
            WaitUntil(drained);
            var empty = kind == Empty;
            using var caller = expires ? null : new CancellationTokenSource();
            Send(output, Command.Finish);
            SendInt(output, empty ? 0 : 1);
            ExpectAck(input);
            Task<int>? call = null;
            long request = 0;
            if (!empty)
            {
                call = rpc.SendControlledAsync(256, new RpcNamedCreditMatrixFixture.Source(256, 0),
                    new RpcNamedCreditMatrixFixture.Source(256, RpcNamedCreditMatrixFixture.RightOffset),
                    caller?.Token ?? default).AsTask();
                WaitUntil(() => flow.PendingSendCreditWaiterCount == 2 || call.IsCompleted);
                RequireBlocked(call, session, flow);
                request = RpcNamedCreditMatrixFixture.RequireWaiting(flow, 0b110);
                if (request <= 0 || !requests.Add(request))
                    throw new InvalidOperationException("Missing or repeated terminal request.");
            }
            SendInt(output, request);
            ExpectAck(input);
            if (call is not null && RpcNamedCreditMatrixFixture.RequireWaiting(flow, 0b110) != request)
                throw new InvalidOperationException("Terminal wait changed before sampling.");

            var start = GC.GetTotalAllocatedBytes(true);
            Ack(output); // The server must still see the original owner live after this boundary.
            ExpectAck(input);
            if (call is not null)
                RequireBlocked(call, session, flow); // c1; neither reader was released.
            caller?.Cancel();
            if (call is not null)
            {
                try
                {
                    await call.ConfigureAwait(false);
                    throw new InvalidOperationException("Terminal call succeeded.");
                }
                catch (SharpLinkException e) when (expires && e.Code == SharpLinkErrorCode.DeadlineExceeded) { }
                catch (OperationCanceledException e) when (caller is not null && e.CancellationToken == caller.Token) { }
            }
            else if (expires)
                Thread.Sleep(DeadlineMs);
            var logical = GC.GetTotalAllocatedBytes(true);
            WaitUntil(drained);
            var end = GC.GetTotalAllocatedBytes(true);

            if (ReceiveInt(input) != request)
                throw new InvalidOperationException("Server terminal evidence did not match the request.");
            var server = new Sample(ReceiveInt(input), ReceiveInt(input), ReceiveInt(input));
            rows.Add(new
            {
                kind,
                requestId = request,
                issued = empty ? 0 : 1,
                entered = empty ? 0 : 1,
                pendingClientWaiters = empty ? 0 : 2,
                waiterMask = empty ? 0 : 0b110,
                preCreditSerializedBytes = 0,
                preCreditSerializedWaiterCount = 0,
                clientOutcome = empty ? Empty : expires ? "DeadlineExceeded" : "caller-cancelled",
                callerTokenMatched = !empty && !expires,
                serverReason = empty ? "None" : expires ? "DeadlineExceeded" : "RemoteCancel",
                serverTokenCancelled = !empty,
                serverOwnerMatched = !empty,
                sameSessionDrained = true,
                client = new Sample(start, logical, end),
                server
            });
            if (kind == Measured)
                measured++;
        }
        return measured;
    }

    private static void RequireBlocked(Task<int> call, RpcSession session, StreamFlowController flow)
    {
        if (call.IsCompleted || flow.PendingSendCreditWaiterCount != 2 ||
            flow.SendConnectionCredit != RpcNamedCreditMatrixFixture.ConnectionCredit -
                2 * RpcNamedCreditMatrixFixture.Credit ||
            session.PreCreditSerializedBytes != 0 || session.PreCreditSerializedWaiterCount != 0)
            throw new InvalidOperationException("Both inputs must remain wire-credit blocked.");
    }

    internal void MeasureSignal(Stream input, Stream output, ServerConnectionState connection, Func<bool> drained)
    {
        WaitUntil(drained);
        var empty = ReceiveInt(input) switch
        {
            0 => true,
            1 => false,
            _ => throw new InvalidOperationException("Invalid terminal count.")
        };
        if (!empty)
        {
            // Client has drained before Finish; this peer has also drained.
            // Replace, never reset, the previous generation's two gates.
            Interlocked.Exchange(ref _entered, new TaskCompletionSource<CancellationToken>(
                TaskCreationOptions.RunContinuationsAsynchronously));
            Interlocked.Exchange(ref _release, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        long request, start, logical;
        try
        {
            Ack(output);
            request = ReceiveInt(input);
            if (empty ? request != 0 : request <= 0)
                throw new InvalidOperationException("Bad terminal request ID.");
            var token = default(CancellationToken);
            ServerCallCancellationState? owner = null;
            if (!empty)
            {
                WaitUntil(() => _entered.Task.IsCompleted);
                token = _entered.Task.GetAwaiter().GetResult();
                if (!connection.CallCancellations.TryGetValue(request, out owner) ||
                    owner.InvocationToken != token || owner.Reason != ServerCallCancellationReason.None)
                    throw new InvalidOperationException("Held service did not own the pending stream.");
            }
            Func<bool> signalled = () => token.IsCancellationRequested;
            start = GC.GetTotalAllocatedBytes(true);
            Ack(output);
            ExpectAck(input);
            if (!empty && (!connection.CallCancellations.TryGetValue(request, out var current) ||
                !ReferenceEquals(current, owner) || current.InvocationToken != token ||
                current.Reason != ServerCallCancellationReason.None || token.IsCancellationRequested))
                throw new InvalidOperationException("Terminal fired before both peers started sampling.");
            Ack(output);
            if (!empty)
                WaitUntil(signalled);
            else if (_deadline)
                Thread.Sleep(DeadlineMs);
            logical = GC.GetTotalAllocatedBytes(true); // Server observes cancellation; not business completion.
            if (!empty && owner!.Reason != (_deadline ? ServerCallCancellationReason.DeadlineExceeded :
                    ServerCallCancellationReason.RemoteCancel))
                throw new InvalidOperationException("Unexpected terminal reason.");
        }
        finally { if (!empty) _release.TrySetResult(); }
        WaitUntil(drained);
        var end = GC.GetTotalAllocatedBytes(true);
        SendInt(output, request);
        SendInt(output, start);
        SendInt(output, logical);
        SendInt(output, end);
    }
}
