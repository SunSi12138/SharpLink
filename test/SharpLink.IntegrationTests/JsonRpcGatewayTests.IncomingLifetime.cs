using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface IJsonInboundLifetime : IService
{
    IAsyncEnumerable<int> Block(CancellationToken cancellationToken);

    [Oneway, NonCancellable]
    ValueTask Save(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y);
}

public sealed partial class JsonRpcGatewayTests
{
    private sealed class HeldIncoming(CancellationToken guard) : IJsonInboundLifetime
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<int> Saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Advanced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Seen;
        internal bool IgnoreInputs { get; init; }
        internal bool ReturnEarly { get; init; }

        public async IAsyncEnumerable<int> Block([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Seen = cancellationToken;
            Entered.SetResult();
            // Hold the first MoveNext synchronously, ignoring the call token.
            Release.Task.Wait(guard);
            await Task.Yield();
            var advanced = false;
            try
            {
                yield return 1;
                advanced = true;
            }
            finally { Advanced.SetResult(advanced); }
        }

        public async ValueTask Save(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y)
        {
            Entered.SetResult();
            await Release.Task.WaitAsync(guard);
            if (ReturnEarly) return;
            if (IgnoreInputs) throw new InvalidOperationException("Unread items must be released.");
            var sum = 0;
            await foreach (var item in x) sum += item;
            await foreach (var item in y) sum += item;
            Saved.SetResult(sum);
            throw new InvalidOperationException("Business failure after receiving the upload.");
        }
    }

    [Test]
    public async Task CancellingDuringTheLastOutputFlushDisposesWithoutPullingAgain()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct);
        service.Release.SetResult();
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService<IJsonInboundLifetime>(service);
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var flushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "last-output", null, send: (message, token) =>
        {
            frames.Add(Parse(message));
            if (frames.Count != 2) return ValueTask.CompletedTask;
            flushing.SetResult();
            return new ValueTask(resume.Task.WaitAsync(token));
        });
        await NegotiateOutputAsync(session, ct);
        var response = session.DispatchAsync("""
            {"jsonrpc":"2.0","id":8,"method":"IJsonInboundLifetime.Block","_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}
            """u8.ToArray(), ct).AsTask();
        try
        {
            await flushing.Task.WaitAsync(ct);
            CheckAcceptedOutput(frames[0], "d:1");
            Check(OutputParams(frames[1], "item", "d:1").GetProperty("data").GetInt32() == 1);
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(Cancel), ct) is null);
            Check(Error(Parse((await response.WaitAsync(ct))!)) == -32001);
            Check(service.Seen.IsCancellationRequested && !service.Advanced.Task.IsCompleted);
        }
        finally { resume.TrySetResult(); }
        Check(!await service.Advanced.Task.WaitAsync(ct) && frames.Count == 2);
        await CheckAdmissionReleasedAsync(gateway, ct);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StdioStreamTerminatesWhileTheFirstMoveIsSynchronouslyBlocked(bool deadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct);
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var registration = await node.CreateServiceAsync<IJsonInboundLifetime>(service, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService(registration, "json");
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var input = new Pipe();
        var output = new Pipe();
        using var reader = new StreamReader(output.Reader.AsStream());
        var server = gateway.RunStdioAsync(input.Reader.AsStream(), output.Writer.AsStream(), cancellationToken: ct);
        async Task SendAsync(string json) => await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), ct);
        async Task<JsonElement> ReadAsync() => Parse(Encoding.UTF8.GetBytes((await reader.ReadLineAsync(ct))!));
        await SendAsync(FlowCapabilities);
        CheckOutputCapabilities(await ReadAsync());
        try
        {
            var budget = deadline ? 500 : 10000;
            await SendAsync($$$"""
                {"jsonrpc":"2.0","id":8,"method":"IJsonInboundLifetime.Block","_meta":{"timeoutMs":{{{budget}}},"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1} }}
                """);
            CheckAcceptedOutput(await ReadAsync(), "d:1");
            await service.Entered.Task.WaitAsync(ct);
            var retired = await registration.ReplaceServiceAsync(new HeldIncoming(ct), cancellationToken: ct);
            if (!deadline) await SendAsync(Cancel);
            var terminal = await ReadAsync().WaitAsync(TimeSpan.FromSeconds(4), ct);
            Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == (deadline ? -32002 : -32001));
            Check(service.Seen.IsCancellationRequested && !retired.Retirement.WhenReleased.IsCompleted);
            Check(Error(await CallAsync(gateway, Add)) == -32004);
            service.Release.SetResult();
            await retired.Retirement.WhenReleased.WaitAsync(ct);
            await CheckAdmissionReleasedAsync(gateway, ct);
            await SendAsync(Add);
            CheckEnvelope(await ReadAsync(), """{"jsonrpc":"2.0","id":1,"result":42}""");
        }
        finally
        {
            service.Release.TrySetResult();
            await input.Writer.CompleteAsync();
            await server.WaitAsync(ct);
            await output.Writer.CompleteAsync();
        }
        Check(await reader.ReadLineAsync(ct) is null);
    }

    [Test]
    public async Task MountedStreamCancellationReachesTheHandlerBeforeTheTerminalDespiteABlockedParentCallback()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct);
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var registration = await node.CreateServiceAsync<IJsonInboundLifetime>(service, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService(registration, "json");
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "parent-cancellation", null,
            send: (_, _) => default);
        await NegotiateOutputAsync(session, ct);
        var pending = session.DispatchAsync("""
            {"jsonrpc":"2.0","id":8,"method":"IJsonInboundLifetime.Block","_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}
            """u8.ToArray(), ct).AsTask();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await service.Entered.Task.WaitAsync(ct);
            var call = Active(session).Values.Single();
            // New registrations on the parent run first. A service token linked
            // only by a registration cannot be signalled until this one returns.
            var callback = call.Token.Register(() =>
            {
                blocked.TrySetResult();
                resume.Task.Wait(ct);
            });
            try
            {
                Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(Cancel), ct) is null);
                await blocked.Task.WaitAsync(ct);
                var terminal = Parse((await pending.WaitAsync(ct))!);
                Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == -32001);
                Check(service.Seen.IsCancellationRequested && ActiveStreams(session) == 1);
            }
            finally
            {
                resume.TrySetResult();
                await callback.DisposeAsync();
            }
        }
        finally { service.Release.TrySetResult(); }
        while (node.AdmissionSnapshot.Active != 0 || Volatile.Read(ref ActiveStreams(session)) != 0)
            await Task.Delay(1, ct);
        Check(node.AdmissionSnapshot == default && Active(session).IsEmpty);
    }

    [Test]
    public async Task OneWayUploadRejectsAnInvalidCountBeforeReceipt()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService<IJsonFlow>(new JsonFlow());
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "invalid-count", null, send: (frame, _) =>
        {
            Check(Parse(frame).GetProperty("method").ValueEquals("$/stream/accepted"));
            accepted.SetResult();
            return default;
        });
        await NegotiateOutputAsync(session, ct);
        var result = session.DispatchAsync("""
            {"jsonrpc":"2.0","id":17,"method":"sharplink.stream.open","params":{"method":"IJsonFlow.Record"},"_meta":{"streams":{"version":1,"call":"d:7","inputs":["x"]}}}
            """u8.ToArray(), ct).AsTask();
        await accepted.Task.WaitAsync(ct);
        // No items preceded this complete, so its count of one must fail.
        Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(FlowEnd), ct) is null);
        var terminal = Parse((await result.WaitAsync(ct))!);
        Check(terminal.GetProperty("id").GetInt32() == 17 && Error(terminal) == -32602);
        Check(session.BufferedStreamBytes == 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OneWayUploadAcknowledgesLocalReceiptBeforeBusinessCompletion(bool buffered)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService<IJsonInboundLifetime>(service);
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "receipt", null, send: (frame, _) =>
        {
            Check(Parse(frame).GetProperty("method").ValueEquals("$/stream/accepted"));
            accepted.SetResult();
            return default;
        });
        Task<byte[]?> DispatchAsync(string json) => session.DispatchAsync(Encoding.UTF8.GetBytes(json), ct).AsTask();
        await NegotiateOutputAsync(session, ct);
        var result = DispatchAsync("""
            {"jsonrpc":"2.0","id":17,"method":"sharplink.stream.open","params":{"method":"IJsonInboundLifetime.Save","params":{}},"_meta":{"streams":{"version":1,"call":"d:7","inputs":["x","y"]}}}
            """);
        try
        {
            await accepted.Task.WaitAsync(ct);
            await service.Entered.Task.WaitAsync(ct);
            if (buffered) Check(await DispatchAsync(FlowItem) is null);
            var end = buffered ? FlowEnd : FlowEnd.Replace("\"count\":1", "\"count\":0", StringComparison.Ordinal);
            Check(await DispatchAsync(end) is null);
            Check(!result.IsCompleted);
            if (!buffered) service.Release.SetResult();
            Check(await DispatchAsync("""
                {"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:7","slot":"y","count":0}}
                """) is null);
            var receipt = Parse((await result.WaitAsync(TimeSpan.FromSeconds(4), ct))!);
            CheckEnvelope(receipt, """{"jsonrpc":"2.0","id":17,"result":null}""");
            if (buffered)
            {
                Check(!service.Saved.Task.IsCompleted && session.BufferedStreamBytes > 0);
                Check(Error(await CallAsync(gateway, Add)) == -32004);
            }
        }
        finally { service.Release.TrySetResult(); }
        Check(await service.Saved.Task.WaitAsync(ct) == (buffered ? 3 : 0));
        await CheckAdmissionReleasedAsync(gateway, ct);
        Check(session.BufferedStreamBytes == 0);
    }

    [Test]
    public async Task StreamDeadlinePrecedesBlockedNodeActivationAndKeepsTheLeaseUntilExit()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct);
        var activating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var registration = await node.CreateServiceAsync<IJsonInboundLifetime>(_ =>
        {
            activating.SetResult();
            service.Release.Task.Wait(ct);
            return service;
        }, RpcLifetime.Call, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { MaxActiveStreams = 1 });
        gateway.RegisterService(registration, "json");
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "blocked-factory", null, send: (frame, _) =>
        {
            frames.Add(Parse(frame));
            return default;
        });
        async Task<JsonElement> DispatchAsync(string json)
            => Parse((await session.DispatchAsync(Encoding.UTF8.GetBytes(json), ct))!);
        await NegotiateOutputAsync(session, ct);
        var active = DispatchAsync("""
            {"jsonrpc":"2.0","id":8,"method":"IJsonInboundLifetime.Block","_meta":{"timeoutMs":750,"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}
            """);
        try
        {
            await activating.Task.WaitAsync(ct);
            var retired = await registration.ReplaceServiceAsync(new HeldIncoming(ct), cancellationToken: ct);
            var terminal = await active.WaitAsync(TimeSpan.FromSeconds(4), ct);
            Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == -32002);
            Check(frames.Count == 0 && !retired.Retirement.WhenReleased.IsCompleted);
            Check(node.AdmissionSnapshot.Active == 1 && !service.Entered.Task.IsCompleted);
            Check((await DispatchAsync(Add)).GetProperty("result").GetInt32() == 42);
            Check(Error(await DispatchAsync(OpenRange(9, 1, 2))) == -32004);
            service.Release.SetResult();
            await retired.Retirement.WhenReleased.WaitAsync(ct);
        }
        finally { service.Release.TrySetResult(); }
        Check(node.AdmissionSnapshot.Active == 0 && !service.Entered.Task.IsCompleted && frames.Count == 0);
    }

    private const string SaveOpen = """
        {"jsonrpc":"2.0","id":8,"method":"sharplink.stream.open","params":{"method":"IJsonInboundLifetime.Save"},"_meta":{"streams":{"version":1,"call":"d:7","inputs":["x","y"]}}}
        """;
    private const string SaveEndY = """
        {"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:7","slot":"y","count":0}}
        """;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OneWayReceiptKeepsTheStreamAndUnreadBytesUntilTheFaultingHandlerExits(bool cancelAfterReceipt)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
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
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "receipt-drain", null, send: async (frame, _) =>
        {
            frames.Add(Parse(frame));
            accepted.TrySetResult();
            await flush.Task.WaitAsync(ct);
        });
        Task<byte[]?> DispatchAsync(string json) => session.DispatchAsync(Encoding.UTF8.GetBytes(json), ct).AsTask();
        await NegotiateOutputAsync(session, ct);
        var active = DispatchAsync(SaveOpen);
        var expected = new RpcRolloutHealth(1, 0, false);
        try
        {
            await accepted.Task.WaitAsync(ct);
            Check(frames.Single().GetProperty("method").ValueEquals("$/stream/accepted"));
            Check(await DispatchAsync(FlowItem) is null && await DispatchAsync(FlowEnd) is null);
            Check(await DispatchAsync(SaveEndY) is null);
            // Keep the writer paused until the reader has observed both complete frames.
            if (cancelAfterReceipt) Check(await DispatchAsync(Cancel) is null);
            flush.SetResult();
            CheckEnvelope(Parse((await active.WaitAsync(ct))!), """{"jsonrpc":"2.0","id":8,"result":null}""");
            await service.Entered.Task.WaitAsync(ct);
            Check(rollout.GetHealth("receipt-drain", contract) == expected && node.AdmissionSnapshot.Active == 1);
            Check(session.BufferedStreamBytes == sizeof(int));
            Check(Error(Parse((await DispatchAsync(OpenRange(9, 1, 8)))!)) == -32004);
            Check(Parse((await DispatchAsync(Add))!).GetProperty("result").GetInt32() == 42);
        }
        finally
        {
            flush.TrySetResult();
            service.Release.TrySetResult();
        }
        while (node.AdmissionSnapshot.Active != 0 || session.BufferedStreamBytes != 0) await Task.Delay(5, ct);
        Check(rollout.GetHealth("receipt-drain", contract) == expected && frames.Count == 1);
        CheckOutputResult(Parse((await DispatchAsync(OpenRange(10, 1, 9)))!), 10, "d:9", 1);
        Check(frames.Count == 4);
    }

    [Test]
    public async Task OneWayEarlyReturnStopsOnlyTheUnfinishedSlot()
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
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "early-stop", null, send: (frame, _) =>
        {
            frames.Add(Parse(frame));
            return default;
        });
        Task<byte[]?> DispatchAsync(string json) => session.DispatchAsync(Encoding.UTF8.GetBytes(json), ct).AsTask();
        await NegotiateOutputAsync(session, ct);
        var active = DispatchAsync(SaveOpen);
        try
        {
            await service.Entered.Task.WaitAsync(ct);
            Check(await DispatchAsync(FlowItem) is null && await DispatchAsync(SaveEndY) is null);
            Check(session.BufferedStreamBytes == sizeof(int));
        }
        finally { service.Release.TrySetResult(); }
        CheckEnvelope(Parse((await active.WaitAsync(ct))!), """{"jsonrpc":"2.0","id":8,"result":null}""");
        Check(frames.Count == 2 && frames[0].GetProperty("method").ValueEquals("$/stream/accepted"));
        Check(frames[1].GetProperty("method").ValueEquals("$/stream/stop"));
        var parameters = frames[1].GetProperty("params");
        Check(parameters.GetProperty("slot").ValueEquals("x") && parameters.GetProperty("call").ValueEquals("d:7"));
        Check(await DispatchAsync(FlowEnd) is null && session.BufferedStreamBytes == 0);
    }

    [Test]
    public async Task CancelledOutputFreesItsIdBeforeItsPhysicalReservation()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var held = new HeldIncoming(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            MaxConcurrentRequests = 2,
            MaxActiveStreams = 1,
            StreamWindow = 1
        });
        gateway.RegisterService<IJsonInboundLifetime>(held);
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "reuse", null, send: (bytes, _) =>
        {
            frames.Add(Parse(bytes));
            return default;
        });
        await NegotiateOutputAsync(session, ct);
        var admission = GatewayAdmission(gateway);
        Check(admission.ActivePermits == 0);
        var pending = session.DispatchAsync("""
            {"jsonrpc":"2.0","id":8,"method":"IJsonInboundLifetime.Block","_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}
            """u8.ToArray(), ct).AsTask();
        try
        {
            await held.Entered.Task.WaitAsync(ct);
            CheckAcceptedOutput(frames.Single(), "d:1");
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(Cancel), ct) is null);
            var terminal = Parse((await pending.WaitAsync(ct))!);
            Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == -32001);
            var reused = Parse((await session.DispatchAsync("""
                {"jsonrpc":"2.0","id":8,"method":"IJsonGateway.AddAsync","params":[20,22]}
                """u8.ToArray(), ct))!);
            Check(reused.GetProperty("id").GetInt32() == 8 && reused.GetProperty("result").GetInt32() == 42);
            Check(Active(session).IsEmpty && ActiveStreams(session) == 1 && admission.ActivePermits == 1);
            var blocked = Parse((await session.DispatchAsync(Encoding.UTF8.GetBytes(OpenRange(8, 1, 2)), ct))!);
            Check(blocked.GetProperty("id").GetInt32() == 8 && Error(blocked) == -32004);
            Check(frames.Count == 1);
        }
        finally { held.Release.TrySetResult(); }
        while (admission.ActivePermits != 0) await Task.Delay(1, ct);
        Check(ActiveStreams(session) == 0);
        var next = Parse((await session.DispatchAsync(Encoding.UTF8.GetBytes(OpenRange(8, 1, 3)), ct))!);
        CheckAcceptedOutput(frames[1], "d:3");
        CheckOutputResult(next, 8, "d:3", 1);
    }
}
