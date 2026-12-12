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

// Both arms time successful calls only. Exercise the terminal signal outside
// the timed window, while BOTH inputs of one real request are credit-blocked.
internal sealed class RpcNamedControlFeatureRunner(string profile)
{
    internal const string Deadline = "tcp-named-stream-credit512-deadline";
    internal const string Cancel = "tcp-named-stream-credit512-cancel";
    internal const int DeadlineMs = 2000;
    internal static bool Matches(string profile) => profile is Deadline or Cancel;

    private readonly bool _deadline = profile == Deadline;
    private readonly TaskCompletionSource<CancellationToken> _entered =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long _admitted;
    internal long Admitted => Interlocked.Read(ref _admitted);

    // The first controlled call parks without consuming either input. The next
    // calls use exactly the same ordered two-reader implementation as the baseline.
    internal ValueTask<int> Invoke(RpcNamedCreditMatrixService service, int items,
        IAsyncEnumerable<MatrixCreditItem> left, IAsyncEnumerable<MatrixCreditItem> right,
        CancellationToken token, SharpLinkCallContextValue context)
    {
        if (!token.CanBeCanceled || token.IsCancellationRequested || context.Deadline.HasValue != _deadline)
        {
            var failure = new InvalidOperationException("Wrong cooperative token or deadline at service entry.");
            _entered.TrySetException(failure);
            throw failure;
        }
        if (_release.Task.IsCompletedSuccessfully)
        {
            Interlocked.Increment(ref _admitted);
            return service.SendAsync(items, left, right);
        }
        if (items != 256 || !_entered.TrySetResult(token))
            throw new InvalidOperationException("Unexpected terminal probe.");
        return AwaitReleaseAsync(token);
    }

    private async ValueTask<int> AwaitReleaseAsync(CancellationToken token)
    {
        await _release.Task.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Held inputs were released without cancellation.");
    }

    internal void VerifySignal(Stream input, Stream output, ServerConnectionState connection, Func<bool> drained)
    {
        try
        {
            Ack(output);
            var request = ReceiveInt(input);
            WaitUntil(() => _entered.Task.IsCompleted);
            var token = _entered.Task.GetAwaiter().GetResult();
            if (!connection.CallCancellations.TryGetValue(request, out var owner) ||
                owner.InvocationToken != token || owner.Reason != ServerCallCancellationReason.None)
                throw new InvalidOperationException("The held invocation did not own the waiting request.");
            Ack(output);
            WaitUntil(() => token.IsCancellationRequested);
            if (owner.Reason != (_deadline ? ServerCallCancellationReason.DeadlineExceeded :
                    ServerCallCancellationReason.RemoteCancel))
                throw new InvalidOperationException($"Unexpected cancellation cause on held request {request}: {owner.Reason}.");
        }
        finally { _release.TrySetResult(); }
        WaitUntil(drained);
        Ack(output);
    }

    internal static async Task VerifyTerminalAsync(string profile, IRpcNamedCreditMatrix rpc,
        Stream input, Stream output, RpcSession session, StreamFlowController flow, Func<bool> drained)
    {
        var expires = profile == Deadline;
        using var caller = expires ? null : new CancellationTokenSource();
        Send(output, Command.Finish);
        ExpectAck(input);
        var pending = rpc.SendControlledAsync(256, new RpcNamedCreditMatrixFixture.Source(256, 0),
            new RpcNamedCreditMatrixFixture.Source(256, RpcNamedCreditMatrixFixture.RightOffset),
            caller?.Token ?? default).AsTask();
        WaitUntil(() => flow.PendingSendCreditWaiterCount == 2 || pending.IsCompleted);
        if (pending.IsCompleted || flow.SendConnectionCredit != RpcNamedCreditMatrixFixture.ConnectionCredit -
                2 * RpcNamedCreditMatrixFixture.Credit || session.PreCreditSerializedBytes != 0 ||
            session.PreCreditSerializedWaiterCount != 0)
            throw new InvalidOperationException("Both inputs must wait on exhausted stream credit.");
        var request = RpcNamedCreditMatrixFixture.RequireWaiting(flow, 0b110);
        SendInt(output, request);
        ExpectAck(input);
        if (pending.IsCompleted || RpcNamedCreditMatrixFixture.RequireWaiting(flow, 0b110) != request)
            throw new InvalidOperationException("Terminal probe lost its wait before the signal.");
        caller?.Cancel();
        try
        {
            await pending.ConfigureAwait(false);
            throw new InvalidOperationException("Held request unexpectedly succeeded.");
        }
        catch (SharpLinkException e) when (expires && e.Code == SharpLinkErrorCode.DeadlineExceeded) { }
        catch (OperationCanceledException e) when (caller is not null && e.CancellationToken == caller.Token) { }
        ExpectAck(input);
        WaitUntil(drained);
    }

    internal static object Witness(string profile, long completed) => new
    {
        outcome = profile == Deadline ? "DeadlineExceeded" : "caller-cancelled",
        entered = true,
        pendingClientWaiters = 2,
        deadlineMs = profile == Deadline ? DeadlineMs : 0,
        callerToken = profile == Cancel,
        callerTokenMatched = profile == Cancel,
        serverCancellation = true,
        separateWindow = true,
        physicalDrained = true,
        sameSessionReused = true,
        measuredCallsWithControl = completed
    };
}
