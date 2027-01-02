using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public Task EarlyReturnKeepsBothStopsAndOneReceiptWhenTheDeadlineFiresDuringStop(int heldStop)
        => CheckEarlyReturnDeadlineAsync(heldStop, failWrite: false);

    [Test]
    public Task AFailedStopAfterDeadlineIsATransportFailureAndDoesNotPenalizeTheHandler()
        => CheckEarlyReturnDeadlineAsync(1, failWrite: true);

    private static async Task CheckEarlyReturnDeadlineAsync(int heldStop, bool failWrite)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct) { ReturnEarly = true };
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var registration = await node.CreateServiceAsync<IJsonInboundLifetime>(new HeldIncoming(ct), Expose.On("json"), ct);
        var contract = registration.LastChange.AffectedContracts.Single();
        var rollout = await registration.StageServiceAsync(service, cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(), cancellationToken: ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService(registration, "json");
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var writing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "late-deadline", null, send: (bytes, token) =>
        {
            var frame = Parse(bytes);
            frames.Add(frame);
            if (frames.Count != heldStop + 1 || !frame.GetProperty("method").ValueEquals("$/stream/stop")) return default;
            writing.SetResult(token);
            return new ValueTask(flush.Task.WaitAsync(token));
        });
        await NegotiateOutputAsync(session, ct);
        var response = session.DispatchAsync(Encoding.UTF8.GetBytes(SaveOpen), ct).AsTask();
        try
        {
            await service.Entered.Task.WaitAsync(ct);
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(FlowItem), ct) is null);
            Check(session.BufferedStreamBytes == sizeof(int));
            service.Release.SetResult();
            var write = await writing.Task.WaitAsync(ct);
            var call = Active(session).Single().Value;
            Check(!call.Stream!.Received && !call.Cancellation.IsSignalled);
            call.Cancellation.SignalDeadline();
            Check(call.Token.IsCancellationRequested && write.CanBeCanceled && !write.IsCancellationRequested);
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(Cancel), ct) is null);
            Check(!response.IsCompleted && frames.Count == heldStop + 1);
        }
        finally
        {
            service.Release.TrySetResult();
            // The transport can independently cancel a stalled write after
            // the business deadline. The two failures have different causes.
            if (failWrite) flush.TrySetCanceled();
            else flush.TrySetResult();
        }

        var terminal = Parse((await response.WaitAsync(ct))!);
        Check(Active(session).IsEmpty && ActiveStreams(session) == 0 && session.BufferedStreamBytes == 0);
        Check(node.AdmissionSnapshot.Active == 0);
        await CheckAdmissionReleasedAsync(gateway, ct);
        var health = rollout.GetHealth("late-deadline", contract);
        if (failWrite)
        {
            Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == -32003);
            Check(frames.Count == 2 && health == default);
            return;
        }
        CheckEnvelope(terminal, """{"jsonrpc":"2.0","id":8,"result":null}""");
        Check(frames.Count == 3);
        CheckEnvelope(frames[0], """{"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"d:7","inputCredit":{"x":1,"y":1}}}""");
        var slots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var frame in frames.Skip(1))
        {
            Check(!frame.TryGetProperty("id", out _) && frame.GetProperty("method").ValueEquals("$/stream/stop"));
            var args = frame.GetProperty("params");
            Check(args.GetProperty("call").ValueEquals("d:7") && slots.Add(args.GetProperty("slot").GetString()!));
        }
        Check(slots.SetEquals(["x", "y"]) && health == new RpcRolloutHealth(1, 0, false));
    }

    private sealed class FirstDouble : IJsonFlow
    {
        public async IAsyncEnumerable<int> Double(IAsyncEnumerable<int> x,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var item in x.WithCancellation(cancellationToken))
            {
                yield return item * 2;
                yield break;
            }
        }

        public ValueTask<int> Total(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public ValueTask<int> First(IAsyncEnumerable<int> x, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public ValueTask Record(IAsyncEnumerable<int> x) => throw new NotSupportedException();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DuplexCleanupOutlivesTheCallDeadlineButStopsOnDisconnect(bool disconnect)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService<IJsonFlow>(new FirstDouble());
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "duplex-cleanup", null, send: (bytes, token) =>
        {
            var frame = Parse(bytes);
            frames.Add(frame);
            if (frame.TryGetProperty("id", out _)) replied.SetResult();
            else if (frame.GetProperty("method").ValueEquals("$/stream/accepted")) accepted.SetResult();
            else if (frame.GetProperty("method").ValueEquals("$/stream/stop"))
            {
                writing.SetResult(token);
                return new ValueTask(flush.Task.WaitAsync(token));
            }
            return default;
        });
        var step = 0;
        await session.RunAsync(DriveAsync, transport.Token).WaitAsync(ct);
        Check(Active(session).IsEmpty && ActiveStreams(session) == 0 && session.BufferedStreamBytes == 0);
        Check(frames.Count == (disconnect ? 3 : 5));
        Check(OutputParams(frames[1], "item", "d:7").GetProperty("data").GetInt32() == 6);
        CheckEnvelope(frames[2], """{"jsonrpc":"2.0","method":"$/stream/stop","params":{"call":"d:7","slot":"x"}}""");
        if (disconnect)
        {
            Check((await writing.Task).IsCancellationRequested && !replied.Task.IsCompleted);
            return;
        }
        Check(OutputParams(frames[3], "complete", "d:7").GetProperty("count").GetInt32() == 1);
        CheckOutputResult(frames[4], 17, "d:7", 1);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            switch (step++)
            {
                case 0:
                    await NegotiateOutputAsync(session, token);
                    return Encoding.UTF8.GetBytes(FlowOpen);
                case 1:
                    await accepted.Task.WaitAsync(token);
                    return Encoding.UTF8.GetBytes(FlowItem);
                default:
                    var write = await writing.Task.WaitAsync(token);
                    var call = Active(session).Single().Value;
                    call.Cancellation.SignalDeadline();
                    Check(call.Token.IsCancellationRequested && !write.IsCancellationRequested && !replied.Task.IsCompleted);
                    if (disconnect) await transport.CancelAsync();
                    else
                    {
                        flush.SetResult();
                        await replied.Task.WaitAsync(token);
                    }
                    return null;
            }
        }
    }
}
