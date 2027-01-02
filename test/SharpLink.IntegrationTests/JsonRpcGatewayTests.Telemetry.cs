using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments("Unary", "ok")]
    [Arguments("Unary", "cancelled")]
    [Arguments("Unary", "deadline")]
    [Arguments("Unary", "error")]
    [Arguments("ServerStreaming", "ok")]
    [Arguments("ServerStreaming", "cancelled")]
    [Arguments("OneWay", "ok")]
    public Task MountedNodeReportsOneInboundCallAtTheGatewayTerminal(string kind, string outcome)
        => CheckMountedTerminalAsync(kind, outcome);

    [Test]
    public Task MountedNodeTracesNotificationFailuresWithoutReadingDetailedMessages()
        => CheckMountedTerminalAsync("Unary", "error", new UnreadableMessageException(), notification: true);

    [Test]
    public Task MountedNodeKeepsTheRequestIdAndFailureWhenDetailedMessageThrows()
        => CheckMountedTerminalAsync("Unary", "error", new UnreadableMessageException());

    [Test]
    public void DetailedGatewayErrorUsesTheSameMessageItCheckedAndKeepsTheDetailCode()
    {
        var failure = new ChangingMessageException();
        var mapped = JsonRpcWire.Failure(failure, detailed: true);
        Check(mapped.Code == failure.Code && mapped.DetailCode == failure.DetailCode);
        Check(mapped.Message == "first" && failure.Reads == 1);
    }

    private sealed class ChangingMessageException() : SharpLinkException(SharpLinkErrorCode.InvalidArgument, 42, "invalid")
    {
        internal int Reads;
        public override string Message => ++Reads == 1 ? "first" : new string('x', 1025);
    }

    private sealed class UnreadableMessageException : Exception
    {
        internal int Reads;
        public override string Message
        {
            get
            {
                ++Reads;
                throw new InvalidOperationException("Message is unavailable.");
            }
        }
    }

    private static async Task CheckMountedTerminalAsync(string kind, string outcome,
        UnreadableMessageException? failure = null, bool notification = false)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new JsonGateway { HeldLabel = held };
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var registration = await node.CreateServiceAsync<IJsonGateway>(service, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableDetailedErrors = failure is not null
        });
        gateway.RegisterService(registration, "json");
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "private-session",
            new SharpLinkAuthenticationContext("private-user", "private-tenant"), send: (frame, _) =>
            {
                if (Parse(frame).GetProperty("method").ValueEquals("$/stream/item")) first.TrySetResult();
                return default;
            });
        Task<byte[]?> Dispatch(string request) => session.DispatchAsync(Encoding.UTF8.GetBytes(request), ct).AsTask();

        using var parent = new Activity("host").Start();
        var source = NodeTelemetry.ActivitySource;
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name is "rpc.calls" or "rpc.duration" or "rpc.attempts")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        var records = new ConcurrentQueue<string>();
        meter.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
            records.Enqueue(count == 1 && Valid(tags.ToArray()) ? instrument.Name : "invalid counter"));
        meter.SetMeasurementEventCallback<double>((instrument, seconds, tags, _) =>
            records.Enqueue(double.IsFinite(seconds) && seconds >= 0 && Valid(tags.ToArray()) ? instrument.Name : "invalid duration"));
        meter.Start();
        await NegotiateOutputAsync(session, ct);
        try
        {
            if (failure is not null)
            {
                var pending = Dispatch(notification ? Label.Replace("\"id\":2,", "", StringComparison.Ordinal) : Label);
                await service.Started.Task.WaitAsync(ct);
                held.SetException(failure);
                var response = await pending.WaitAsync(ct);
                Check(service.LabelCalls == 1);
                if (notification) Check(response is null && failure.Reads == 0);
                else
                {
                    var reply = Parse(response!);
                    Check(reply.GetProperty("id").GetInt32() == 2 && Error(reply) == -32603);
                    Check(reply.GetProperty("error").GetProperty("message").ValueEquals("Internal") && failure.Reads == 1);
                }
            }
            else if (kind == "OneWay")
                Check(await Dispatch(Notify) is null && service.Observed == 35);
            else if (kind == "ServerStreaming")
            {
                var pending = Dispatch(OpenRange(8, 2, 1));
                await first.Task.WaitAsync(ct);
                Check(records.IsEmpty && spans.IsEmpty && !pending.IsCompleted);
                if (outcome == "cancelled")
                {
                    Check(await Dispatch(Cancel) is null);
                    Check(Error(Parse((await pending.WaitAsync(ct))!)) == -32001);
                }
                else
                {
                    Check(await Dispatch("""
                        {"jsonrpc":"2.0","method":"$/stream/credit","params":{"call":"d:1","slot":"$out","credit":1}}
                        """) is null);
                    CheckOutputResult(Parse((await pending.WaitAsync(ct))!), 8, "d:1", 2);
                }
            }
            else
            {
                var pending = Dispatch(outcome == "deadline" ? Label.Insert(1, "\"_meta\":{\"timeoutMs\":1000},") : Label);
                await service.Started.Task.WaitAsync(ct);
                Check(records.IsEmpty && spans.IsEmpty && !pending.IsCompleted);
                if (outcome == "cancelled")
                    Check(await Dispatch("""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":2}}""") is null);
                else if (outcome == "error") held.SetException(new InvalidOperationException("Private failure."));
                else if (outcome == "ok") held.SetResult("private-value");
                var reply = Parse((await pending.WaitAsync(ct))!);
                Check(outcome switch
                {
                    "ok" => reply.GetProperty("result").ValueEquals("private-value"),
                    "cancelled" => Error(reply) == -32001,
                    "deadline" => Error(reply) == -32002,
                    _ => Error(reply) == -32603
                });
                if (!held.Task.IsCompleted) Check(node.AdmissionSnapshot.Active == 1);
            }
            Verify();
        }
        finally { held.TrySetResult("late"); }
        var retired = await registration.RemoveServiceAsync(cancellationToken: ct);
        await retired.Retirement.WhenReleased.WaitAsync(ct);
        Verify();

        bool Valid(IEnumerable<KeyValuePair<string, object?>> tags)
        {
            var values = tags.ToDictionary(pair => pair.Key, pair => pair.Value);
            return values.Count == 4 && values["rpc.direction"] is "inbound" && values["transport.role"] is "listener"
                && Equals(values["rpc.kind"], kind) && Equals(values["rpc.outcome"], outcome);
        }

        void Verify()
        {
            Check(records.Order().SequenceEqual(["rpc.calls", "rpc.duration"]));
            var span = spans.Single();
            Check(span.OperationName == "rpc.call" && span.Kind == ActivityKind.Server && Valid(span.TagObjects));
            if (outcome == "ok") Check(!span.Events.Any(item => item.Name == "rpc.failure"));
            else if (outcome == "error")
                NodeV5Tests.CheckFailureEvent(span, SharpLinkErrorCode.Internal, "Execute", "application", false);
            else if (outcome == "deadline")
                NodeV5Tests.CheckFailureEvent(span, SharpLinkErrorCode.DeadlineExceeded, "Execute", "deadline", true);
            else NodeV5Tests.CheckFailureEvent(span, SharpLinkErrorCode.Cancelled, "Execute", "caller", true);
            Check(span.Status == (outcome == "ok" ? ActivityStatusCode.Ok : ActivityStatusCode.Error)
                && span.StatusDescription is null && span.ParentSpanId == parent.SpanId && Activity.Current == parent);
        }
    }
}
