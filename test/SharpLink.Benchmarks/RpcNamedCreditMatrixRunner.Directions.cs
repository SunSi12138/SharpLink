using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Runtime;
using static SharpLink.Benchmarks.RpcFeaturePeer;

namespace SharpLink.Benchmarks;

internal static partial class RpcNamedCreditMatrixRunner
{
    private static async Task<object> MeasureDirectionsAsync(IRpcNamedCreditMatrix rpc, string profile, Stream input,
        Stream output, RpcSession session, StreamFlowController flow, Func<bool> drained,
        CancellationTokenSource deadline, List<object> rows)
    {
        var upload = profile != Output;
        var download = profile != Post;
        var batch = 0;
        var inputOwner = string.Empty;
        Renew();
        Send(output, Command.Hold);
        ExpectAck(input);
        var source = new RpcNamedCreditMatrixFixture.Source(256, 0);
        if (download)
        {
            var stream = upload ? rpc.ExchangeAsync(256, 256, source) : rpc.DownloadAsync(256);
            await using var reader = stream.GetAsyncEnumerator();
            // Start the call, then leave the client reader parked. The peer reports the
            // actual direction-0 owner and rechecks it before it releases its input gate.
            if (!await reader.MoveNextAsync().ConfigureAwait(false) ||
                reader.Current.Number != RpcNamedCreditMatrixFixture.RightOffset)
                throw new InvalidOperationException("Missing initial output.");
            var request = ReceiveInt(input);
            if (request == 0 || (upload && InputWaiter() != request))
                throw new InvalidOperationException("Duplex directions did not block together on the same call.");
            Send(output, Command.Release);
            ExpectAck(input);
            for (var i = 1; i < 256; i++)
                if (!await reader.MoveNextAsync().ConfigureAwait(false) ||
                    reader.Current.Number != RpcNamedCreditMatrixFixture.RightOffset + i)
                    throw new InvalidOperationException("Output order changed after release.");
            if (await reader.MoveNextAsync().ConfigureAwait(false))
                throw new InvalidOperationException("Extra output after the witness.");
        }
        else
        {
            var call = rpc.PostAsync(-1, 0, 256, source);
            _ = InputWaiter();
            Send(output, Command.Release);
            // The server reads every item, but still cannot finish this handler.
            ExpectAck(input);
            await call.ConfigureAwait(false);
            Send(output, Command.Finish);
            ExpectAck(input);
        }
        WaitUntil(drained);
        await WindowAsync("warmup", 0, 0, 128).ConfigureAwait(false);
        await WindowAsync("warmup", 128, 128, 32).ConfigureAwait(false);
        await WindowAsync("warmup", 1024, 1024, 32).ConfigureAwait(false);
        await WindowAsync("warmup", 0, 0, 128).ConfigureAwait(false);

        // Vary one direction at a time. Neither upload nor download is a surrogate for the other.
        var sizes = new List<(int Up, int Down)> { (128, 128) };
        if (upload)
            sizes.Add((1024, 128));
        if (download)
            sizes.Add((128, 1024));
        for (var round = 0; round < 2; round++)
        {
            await WindowAsync("control", 0, 0, 0).ConfigureAwait(false);
            await WindowAsync("fixed-flow", 0, 0, FixedFlows).ConfigureAwait(false);
            foreach (var size in sizes)
                await WindowAsync("steady-item", size.Up, size.Down, FixedFlows).ConfigureAwait(false);
            sizes.Reverse();
        }
        return new
        {
            creditBytes = RpcNamedCreditMatrixFixture.Credit,
            itemBytes = sizeof(int),
            clientWaiters = upload ? 1 : 0,
            clientWaiterKind = inputOwner,
            serverWaiters = download ? 1 : 0,
            directions = profile == Duplex ? new[] { 1, 0 } : new[] { upload ? 1 : 0 },
            completedItemsPerDirection = 256,
            simultaneousSameRequest = profile == Duplex,
            localReturnBeforeHandlerCompletion = profile == Post,
            sameSession = true,
            separateWindow = true
        };

        long InputWaiter()
        {
            WaitUntil(() => flow.PendingSendCreditWaiterCount == 1);
            if (flow.SendConnectionCredit != RpcNamedCreditMatrixFixture.ConnectionCredit - RpcNamedCreditMatrixFixture.Credit ||
                session.PreCreditSerializedBytes != 0 || session.PreCreditSerializedWaiterCount != 0)
                throw new InvalidOperationException("Input did not block on its own wire credit.");
            // OneWay may use the unpooled wire-credit owner. Record it rather than
            // claiming it uses the pooled waiter observed on a normal generated upload.
            return RpcNamedCreditMatrixFixture.RequireWaiting(flow, 0b010, profile == Post, out inputOwner);
        }

        void Renew()
        {
            deadline.Token.ThrowIfCancellationRequested();
            deadline.CancelAfter(PeerWatchdog);
        }

        async Task WindowAsync(string kind, int up, int down, int count)
        {
            Renew();
            WaitUntil(drained);
            up = upload ? up : 0;
            down = download ? down : 0;
            var id = ++batch;
            var items = new RpcNamedCreditMatrixFixture.Source(up, 0);
            Send(output, Command.Begin);
            if (!download)
            {
                SendInt(output, id);
                SendInt(output, count);
                SendInt(output, up);
            }
            ExpectAck(input);
            var local = 0;
            var read = 0L;
            var start = GC.GetTotalAllocatedBytes(true);
            for (; local < count; local++)
            {
                if (!download)
                {
                    await rpc.PostAsync(id, local, up, items).ConfigureAwait(false);
                    continue;
                }
                var stream = upload ? rpc.ExchangeAsync(up, down, items) : rpc.DownloadAsync(down);
                var seen = 0;
                await foreach (var item in stream.ConfigureAwait(false))
                    if (item.Number != RpcNamedCreditMatrixFixture.RightOffset + seen++)
                        throw new InvalidOperationException("Output identity or sequence mismatch.");
                if (seen != down)
                    throw new InvalidOperationException("Output count mismatch.");
                read += seen;
            }
            var logical = GC.GetTotalAllocatedBytes(true);
            WaitUntil(drained);
            var final = GC.GetTotalAllocatedBytes(true);
            Send(output, Command.End);
            var peer = new Side(ReceiveInt(input), ReceiveInt(input), ReceiveInt(input), ReceiveInt(input), ReceiveInt(input));
            var received = download ? peer.Completed : ReceiveInt(input);
            if (received != count || peer.Completed != count)
                throw new InvalidOperationException("Remote input EOF or business completion missing.");
            if (kind == "warmup")
                return;
            rows.Add(new
            {
                kind,
                flows = count,
                inputItemsPerFlow = up,
                outputItemsPerFlow = down,
                totalInputItems = received * up,
                totalOutputItems = read,
                localAccepted = download ? (int?)null : local,
                remoteInputConsumed = upload ? (long?)received : null,
                remoteCompleted = peer.Completed,
                sameSessionDrained = true,
                client = new Side(start, logical, final, 0, local),
                server = peer
            });
        }
    }
}
