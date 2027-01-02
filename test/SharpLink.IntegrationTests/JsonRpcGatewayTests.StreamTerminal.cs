using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EarlyReturnStopsBothInputsWhenCancellationArrivesDuringCleanup(bool byId)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct) { ReturnEarly = true };
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService<IJsonInboundLifetime>(service);
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var firstStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "early-return", null, send: (bytes, token) =>
        {
            var frame = Parse(bytes);
            frames.Add(frame);
            if (frame.GetProperty("method").ValueEquals("$/stream/stop") && firstStop.TrySetResult())
                return new ValueTask(flush.Task.WaitAsync(token));
            return default;
        });
        await NegotiateOutputAsync(session, ct);
        var response = session.DispatchAsync(Encoding.UTF8.GetBytes(SaveOpen), ct).AsTask();
        try
        {
            await service.Entered.Task.WaitAsync(ct);
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(FlowItem), ct) is null);
            service.Release.TrySetResult();
            await firstStop.Task.WaitAsync(ct);
            const string stop = """{"jsonrpc":"2.0","method":"$/stream/cancel","params":{"call":"d:7"}}""";
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(byId ? Cancel : stop), ct) is null);
            Check(!response.IsCompleted && frames.Count == 2);
        }
        finally
        {
            service.Release.TrySetResult();
            flush.TrySetResult();
        }
        CheckEnvelope(Parse((await response.WaitAsync(ct))!), """{"jsonrpc":"2.0","id":8,"result":null}""");
        Check(frames.Count == 3 && frames[0].GetProperty("method").ValueEquals("$/stream/accepted"));
        var slots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var frame in frames.Skip(1))
        {
            Check(frame.GetProperty("method").ValueEquals("$/stream/stop"));
            var args = frame.GetProperty("params");
            Check(args.GetProperty("call").ValueEquals("d:7") && slots.Add(args.GetProperty("slot").GetString()!));
        }
        Check(slots.SetEquals(["x", "y"]) && Active(session).IsEmpty && ActiveStreams(session) == 0 &&
            session.BufferedStreamBytes == 0);
        await CheckAdmissionReleasedAsync(gateway, ct);
    }

    [Test]
    [Arguments("deadline", -32002)]
    [Arguments("credential", -32006)]
    [Arguments("request", -32001)]
    [Arguments("transport", -32001)]
    [Arguments("reserved", -32001)]
    [Arguments("stream", -32001)]
    [Arguments("invalid", -32602)]
    public async Task FirstStreamFailureWinsWhileAcceptedIsFlushing(string first, int expected)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            MaxActiveStreams = 1,
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        var service = new HeldIncoming(ct);
        gateway.RegisterService<IJsonInboundLifetime>(service);
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var identity = first == "credential"
            ? new SharpLinkAuthenticationContext("alice", expiresAt: DateTimeOffset.UtcNow.AddMinutes(1))
            : null;
        var flushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "held-accept", identity, send: (bytes, token) =>
        {
            frames.Add(Parse(bytes));
            flushing.TrySetResult();
            return new ValueTask(resume.Task.WaitAsync(token));
        });
        await NegotiateOutputAsync(session, ct);
        var response = session.DispatchAsync(Encoding.UTF8.GetBytes(SaveOpen), transport.Token).AsTask();
        const string stop = """{"jsonrpc":"2.0","method":"$/stream/cancel","params":{"call":"d:7"}}""";
        try
        {
            await flushing.Task.WaitAsync(ct);
            Check(frames.Single().GetProperty("method").ValueEquals("$/stream/accepted"));
            var call = Active(session).Single().Value;
            // Drive the same callback as the timer, with no dependency on wall-clock scheduling.
            switch (first)
            {
                case "deadline" or "credential": call.Cancellation.SignalDeadline(); break;
                case "request": await ControlAsync(Cancel); break;
                case "transport": transport.Cancel(); break;
                case "reserved":
                    // Hold the winning stop between its CAS and token publication.
                    // Checking IsCancellationRequested alone cannot protect this interval.
                    Check(call.Cancellation.TryReserveStop());
                    try { await ControlAsync(FlowEnd); }
                    finally { call.Cancellation.PublishCancellation(); }
                    break;
                case "stream": await ControlAsync(stop); break;
                case "invalid": await ControlAsync(FlowEnd); break; // count 1 before any item
            }
            Check(call.Token.IsCancellationRequested);
            if (first is "deadline" or "credential") await ControlAsync(stop);
            else await ControlAsync(FlowEnd);
            call.Cancellation.SignalDeadline();
            await ControlAsync(Cancel);
            await ControlAsync(FlowItem);
            Check(!response.IsCompleted && session.BufferedStreamBytes == 0);
        }
        finally
        {
            resume.TrySetResult();
            service.Release.TrySetResult();
        }

        var terminal = Parse((await response.WaitAsync(ct))!);
        Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == expected);
        Check(!service.Entered.Task.IsCompleted && Active(session).IsEmpty && ActiveStreams(session) == 0);
        await ControlAsync(stop);
        Check(frames.Count == 1 && session.BufferedStreamBytes == 0);
        await CheckAdmissionReleasedAsync(gateway, ct);

        async Task ControlAsync(string frame)
            => Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(frame), ct) is null);
    }

    [Test]
    [Arguments("reserved-before-item", -32001)]
    [Arguments("reserved-before-last", -32001)]
    [Arguments("deadline-before-last", -32002)]
    [Arguments("receipt-before-deadline", 0)]
    [Arguments("receipt-before-transport", 0)]
    [Arguments("receipt-with-handler", 0)]
    public async Task OneWayReceiptAndCancellationHaveOneWinner(string order, int error)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var service = new HeldIncoming(ct) { IgnoreInputs = true };
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var registration = await node.CreateServiceAsync<IJsonInboundLifetime>(new HeldIncoming(ct), Expose.On("json"), ct);
        var contract = registration.LastChange.AffectedContracts.Single();
        var rollout = await registration.StageServiceAsync(service, cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(), cancellationToken: ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { MaxActiveStreams = 1 });
        gateway.RegisterService(registration, "json");
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "receipt-race", null, send: (frame, token) =>
        {
            frames.Add(Parse(frame));
            accepted.TrySetResult();
            return new ValueTask(flush.Task.WaitAsync(token));
        });
        await NegotiateOutputAsync(session, ct);
        var response = session.DispatchAsync(Encoding.UTF8.GetBytes(SaveOpen), transport.Token).AsTask();
        var running = order == "receipt-with-handler";
        JsonRpcBridgeDispatcher.Call? reserved = null;
        try
        {
            await accepted.Task.WaitAsync(ct);
            Check(frames.Single().GetProperty("method").ValueEquals("$/stream/accepted"));
            var call = Active(session).Single().Value;
            if (running)
            {
                flush.SetResult();
                await service.Entered.Task.WaitAsync(ct);
            }
            if (order == "reserved-before-item") Reserve(call);
            await ControlAsync(FlowItem);
            await ControlAsync(FlowEnd);
            if (order == "reserved-before-last") Reserve(call);
            if (order == "deadline-before-last") call.Cancellation.SignalDeadline();
            await ControlAsync(SaveEndY);
            if (error == 0)
            {
                await ControlAsync(Cancel);
                Check(!call.Cancellation.IsSignalled);
            }
            if (order == "receipt-before-transport") transport.Cancel();
            else if (error == 0) call.Cancellation.SignalDeadline();

            Check(call.Cancellation.IsSignalled);
            var bytes = session.BufferedStreamBytes;
            var received = call.Stream!.Received;
            flush.TrySetResult();
            // Keep the owner between reservation and publication until the
            // dispatcher has made its decision and returned the original ID.
            var terminal = Parse((await response.WaitAsync(ct))!);
            if (error == 0) CheckEnvelope(terminal, """{"jsonrpc":"2.0","id":8,"result":null}""");
            else Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == error);
            Check(received == (error == 0) && bytes == (order == "reserved-before-item" ? 0 : sizeof(int)));
            Check(service.Entered.Task.IsCompleted == running && Active(session).IsEmpty);
            if (reserved != null) Check(!call.Token.IsCancellationRequested);
            if (running)
            {
                Check(node.AdmissionSnapshot.Active == 1 && session.BufferedStreamBytes == sizeof(int));
                Check(ActiveStreams(session) == 1);
            }
            await ControlAsync(FlowItem);
            await ControlAsync(FlowEnd);
            await ControlAsync(SaveEndY);
        }
        finally
        {
            reserved?.Cancellation.PublishCancellation();
            flush.TrySetResult();
            service.Release.TrySetResult();
        }

        while (node.AdmissionSnapshot.Active != 0 || Volatile.Read(ref ActiveStreams(session)) != 0)
            await Task.Delay(5, ct);
        Check(frames.Count == 1 && session.BufferedStreamBytes == 0 && service.Entered.Task.IsCompleted == running);
        var expected = error switch
        {
            0 => new RpcRolloutHealth(1, 0, false),
            -32002 => new RpcRolloutHealth(1, 1, false),
            _ => default
        };
        Check(rollout.GetHealth("receipt-race", contract) == expected);
        CheckOutputResult(Parse((await session.DispatchAsync(Encoding.UTF8.GetBytes(OpenRange(9, 1, 8)), ct))!), 9, "d:8", 1);

        void Reserve(JsonRpcBridgeDispatcher.Call call)
        {
            Check(call.Cancellation.TryReserveStop());
            reserved = call;
        }

        async Task ControlAsync(string frame)
            => Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(frame), ct) is null);
    }

    [Test]
    [Arguments(true, -32001)]
    [Arguments(false, -32603)]
    public async Task RequestCancellationAndAnUnreadUploadFailureHaveOneWinner(bool reserve, int expected)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct) { IgnoreInputs = true };
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService<IJsonInboundLifetime>(service);
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "cancel-and-fail", null, send: (bytes, _) =>
        {
            frames.Add(Parse(bytes));
            return default;
        });
        await NegotiateOutputAsync(session, ct);
        var response = session.DispatchAsync(Encoding.UTF8.GetBytes(SaveOpen), ct).AsTask();
        JsonRpcBridgeDispatcher.Call? reserved = null;
        try
        {
            await service.Entered.Task.WaitAsync(ct);
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(FlowItem), ct) is null);
            Check(session.BufferedStreamBytes == sizeof(int));
            var call = Active(session).Single().Value;
            if (reserve)
            {
                // Hold the request-ID cancellation between winning the decision and
                // waking the waiter. The unread handler now finishes with its own error.
                Check(call.Cancellation.TryReserveStop());
                reserved = call;
            }
            service.Release.SetResult();
            var terminal = Parse((await response.WaitAsync(ct))!);
            Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == expected);
            Check(!call.Token.IsCancellationRequested);
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(Cancel), ct) is null);
            Check(Active(session).IsEmpty && ActiveStreams(session) == 0 && session.BufferedStreamBytes == 0);
            Check(frames.Single().GetProperty("method").ValueEquals("$/stream/accepted"));
        }
        finally
        {
            reserved?.Cancellation.PublishCancellation();
            service.Release.TrySetResult();
        }
        await CheckAdmissionReleasedAsync(gateway, ct);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_active")]
    private static extern ref ConcurrentDictionary<string, JsonRpcBridgeDispatcher.Call> Active(JsonRpcBridgeDispatcher.Session session);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_streamCount")]
    private static extern ref int ActiveStreams(JsonRpcBridgeDispatcher.Session session);
}
