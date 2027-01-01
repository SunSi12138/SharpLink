using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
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

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_active")]
        static extern ref ConcurrentDictionary<string, JsonRpcBridgeDispatcher.Call> Active(JsonRpcBridgeDispatcher.Session session);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_streamCount")]
        static extern ref int ActiveStreams(JsonRpcBridgeDispatcher.Session session);
    }
}
