using System.Text;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CandidateHealthIncludesFactoryAndResponseEncodingFailures(bool activationFails)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-terminal-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseLimits(new NodeLimits { MaxPayloadBytes = 256 }).Build();
        var primary = new JsonGateway();
        await using var service = await server.CreateServiceAsync<IJsonGateway>(primary, Expose.On("api"), ct);
        var contract = service.LastChange.AffectedContracts.Single();
        var oversized = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        oversized.SetResult(new string('x', 2048));
        var candidate = new JsonGateway { HeldLabel = oversized };
        var attempts = 0;
        var rollout = await service.StageServiceAsync(_ =>
        {
            Interlocked.Increment(ref attempts);
            return activationFails ? throw new InvalidOperationException("Activation failed.") : candidate;
        }, RpcLifetime.Call, cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(1, 100), cancellationToken: ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var proxy = peer.GetProxy<IJsonGateway>();
        await ExpectAsync<SharpLinkException>(() => proxy.LabelAsync("x", 1).AsTask(),
            e => e.Code == (activationFails ? SharpLinkErrorCode.RemoteError : SharpLinkErrorCode.ResourceExhausted));
        var binding = server.Peers.Sessions.Single().SessionId;
        Check(rollout.GetHealth(binding, contract) == new RpcRolloutHealth(1, 1, true),
            "A failure outside the generated handler was not counted exactly once.");
        Check(await proxy.AddAsync(40, 2) == 42 && primary.AddCalls == 1 && attempts == 1,
            "A failed candidate was selected again after suspension.");
    }

    [Test]
    public async Task StructuredRolloutChangesShareRevisionChecksAndPropagateInvalidInputAndCancellation()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        var staged = await service.TryStageServiceAsync(_ => new Counter(2), RpcLifetime.Call, service.Revision, ct);
        Check(staged.Succeeded, "The factory candidate was not published.");
        var rollout = staged.Value!;
        var revision = rollout.Revision;
        var conflict = await service.TryStageServiceAsync(new Counter(3), revision, ct);
        Check(!conflict.Succeeded && conflict.Code == RpcChangeCode.RolloutInProgress, "A competing candidate was accepted.");
        await ExpectAsync<ArgumentOutOfRangeException>(() => rollout.TrySetWeightAsync(101, revision, ct).AsTask(), _ => true);
        await ExpectAsync<OperationCanceledException>(() => rollout.TryDiscardAsync(revision, new(true)).AsTask(), _ => true);
        Check(rollout.Revision == revision, "A rejected change advanced the revision.");
        var changed = await rollout.TrySetWeightAsync(20, revision, ct);
        Check(changed.Succeeded && changed.Value!.Revision == revision + 1 && node.GetChange(changed.Value.OperationId) == changed.Value,
            "A successful weight change had no publication receipt.");
        Check((await rollout.TryUpdateHealthAsync(new(), revision, ct)).Code == RpcChangeCode.Conflict,
            "A stale policy overwrote a newer revision.");
        var policy = await rollout.TryUpdateHealthAsync(new(), rollout.Revision, ct);
        Check(policy.Succeeded, "The matching policy revision was rejected.");
        var expected = rollout.Revision;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ChangeResult<ChangeReceipt>> FinishAsync(bool promote)
        {
            await release.Task.WaitAsync(ct);
            return promote ? await rollout.TryPromoteAsync(expected, ct) : await rollout.TryDiscardAsync(expected, ct);
        }
        var race = Task.WhenAll(FinishAsync(true), FinishAsync(false));
        release.SetResult();
        var results = await race;
        Check(results.Count(x => x.Succeeded) == 1 && results.Count(x => x.Code == RpcChangeCode.Conflict) == 1 &&
            service.Revision == expected + 1, "Promotion and discard did not have exactly one winner.");
        await results.Single(x => x.Succeeded).Value!.Retirement.WaitAsync(ct);
    }
}

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task V5CancellationStillWinsWhenTheGatewayContinuationRunsPastDeadline(bool lateAttachment)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var service = await node.CreateServiceAsync<IJsonGateway>(new JsonGateway(), Expose.On("json"), ct);
        var contract = service.LastChange.AffectedContracts.Single();
        var rollout = await service.StageServiceAsync(new JsonGateway(), cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(), cancellationToken: ct);
        var sample = rollout.Sample("peer", contract)!;

        // Model the clock at continuation time while keeping the call timer from winning the race.
        var snapshot = new SharpLinkCallContextSnapshot("peer", null,
            RpcDeadline.Create(TimeSpan.Zero, TimeProvider.System), TimeProvider.System);
        using var call = new JsonRpcBridgeDispatcher.Call(snapshot, TimeSpan.FromHours(1), default, expiresFirst: false);
        IGatewayHealthObserver observer = call;
        if (!lateAttachment) observer.AttachHealth(sample);
        call.Cancel();
        var failure = new OperationCanceledException(call.Token);
        call.CompleteHealth(failure);
        if (lateAttachment) observer.AttachHealth(sample);
        Check(rollout.GetHealth("peer", contract) == default);
        Check(JsonRpcErrorCodeMapper.ToJsonRpcCode(call.Map(failure, false).Code) == -32001);
    }

    [Test]
    [Arguments("request", -32001)]
    [Arguments("transport", -32001)]
    [Arguments("deadline", -32002)]
    [Arguments("credential", -32006)]
    [Arguments("clock", -32006)]
    public void V5GatewayMapsTheFirstCauseWhenCredentialsExpireBeforeTheContinuation(string cause, int expected)
    {
        // Model the continuation after expiry. Only the two timer cases publish
        // a timeout, and only the credential timer was set by the identity.
        var identity = new SharpLinkAuthenticationContext("alice", expiresAt: DateTimeOffset.UnixEpoch);
        var budget = cause is "deadline" or "credential" ? TimeSpan.Zero : TimeSpan.FromHours(1);
        var snapshot = new SharpLinkCallContextSnapshot("peer", identity,
            RpcDeadline.Create(budget, TimeProvider.System), TimeProvider.System);
        using var transport = new CancellationTokenSource();
        using var call = new JsonRpcBridgeDispatcher.Call(snapshot, budget, transport.Token,
            expiresFirst: cause != "deadline");
        if (cause == "request") call.Cancel();
        if (cause is "request" or "transport") transport.Cancel();
        Check(call.Token.IsCancellationRequested == (cause != "clock"));
        var failure = new OperationCanceledException(call.Token);
        Check(JsonRpcErrorCodeMapper.ToJsonRpcCode(call.Map(failure, false).Code) == expected);
        // Admission can report its own deadline after waking up to a cancelled caller.
        var admission = new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Admission expired.");
        Check(JsonRpcErrorCodeMapper.ToJsonRpcCode(call.Map(admission, false).Code) == expected);
        if (cause is "request" or "transport")
        {
            foreach (var error in new Exception[] { failure, admission })
            {
                var mapped = call.Map(error, false);
                var progress = new RpcFailureTrace(inbound: true);
                call.TraceInterruption(progress, error, mapped.Code);
                Check(progress.Capture(mapped, attempt: false).Source == (cause == "request" ? "caller" : "transport"));
            }
        }
    }

    [Test]
    public async Task V5HealthIncludesJsonExpansionButExcludesNotifications()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        var primary = new JsonGateway();
        await using var service = await node.CreateServiceAsync<IJsonGateway>(primary, Expose.On("json"), ct);
        var contract = service.LastChange.AffectedContracts.Single();
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        held.SetResult(new string('\0', 60)); // Fits in SharpPack. JSON requires six bytes per escaped NUL.
        var candidate = new JsonGateway { HeldLabel = held };
        var rollout = await service.StageServiceAsync(candidate, cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(2, 50), cancellationToken: ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { MaxJsonPayloadBytes = 256 });
        gateway.RegisterService(service, "json");
        var notification = Add.Replace("\"id\":1,", "", StringComparison.Ordinal);
        Check(await gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(notification), ct) == null);
        Check(candidate.AddCalls == 1 && rollout.GetHealth(gateway.LocalSessionId, contract).Completed == 0);
        Check((await CallAsync(gateway, Add)).GetProperty("result").GetInt32() == 42);
        Check(rollout.GetHealth(gateway.LocalSessionId, contract) == new RpcRolloutHealth(1, 0, false));
        Check(Error(await CallAsync(gateway, Label)) == -32004);
        Check(candidate.LabelCalls == 1 && rollout.GetHealth(gateway.LocalSessionId, contract) == new RpcRolloutHealth(2, 1, true));
        Check((await CallAsync(gateway, Add)).GetProperty("result").GetInt32() == 42 && primary.AddCalls == 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task V5HealthClassifiesDetachedJsonCallsOnceAtTheirLogicalTerminal(bool deadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var service = await node.CreateServiceAsync<IJsonGateway>(new JsonGateway(), Expose.On("json"), ct);
        var contract = service.LastChange.AffectedContracts.Single();
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = new JsonGateway { HeldLabel = held };
        var rollout = await service.StageServiceAsync(candidate, cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(), cancellationToken: ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService(service, "json");
        var expected = deadline ? new RpcRolloutHealth(1, 1, false) : default;
        try
        {
            var request = deadline ? Label.Insert(1, "\"_meta\":{\"timeoutMs\":500},") : Label;
            var active = gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(request), ct).AsTask();
            await candidate.Started.Task.WaitAsync(ct);
            if (!deadline)
                await gateway.HandleMessageAsync("""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":2}}"""u8.ToArray(), ct);
            Check(Error(Parse((await active.WaitAsync(ct))!)) == (deadline ? -32002 : -32001));
            Check(rollout.GetHealth(gateway.LocalSessionId, contract) == expected && node.AdmissionSnapshot.Active == 1);
        }
        finally { held.TrySetException(new InvalidOperationException("Late candidate failure.")); }
        while (node.AdmissionSnapshot.Active != 0) await Task.Delay(5, ct);
        Check(rollout.GetHealth(gateway.LocalSessionId, contract) == expected);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task V5HealthSettlesWhileTheCandidateFactoryIsStillBlocked(bool deadline, bool lateFailure)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = new JsonGateway();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var service = await node.CreateServiceAsync<IJsonGateway>(new JsonGateway(), Expose.On("json"), ct);
        var contract = service.LastChange.AffectedContracts.Single();
        var rollout = await service.StageServiceAsync(_ =>
        {
            entered.SetResult();
            release.Task.Wait(ct);
            if (lateFailure) throw new InvalidOperationException("Late activation failure.");
            return candidate;
        }, RpcLifetime.Call, cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        // Keep the window open so suspension cannot hide a second completion.
        await rollout.UpdateHealthAsync(new(), cancellationToken: ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService(service, "json");
        var expected = deadline ? new RpcRolloutHealth(1, 1, false) : default;
        try
        {
            var request = deadline ? Label.Insert(1, "\"_meta\":{\"timeoutMs\":750},") : Label;
            var pending = gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(request), ct).AsTask();
            await entered.Task.WaitAsync(ct);
            Check(rollout.GetHealth(gateway.LocalSessionId, contract) == default);
            if (!deadline)
                await gateway.HandleMessageAsync("""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":2}}"""u8.ToArray(), ct);
            var reply = Parse((await pending.WaitAsync(TimeSpan.FromSeconds(4), ct))!);
            Check(Error(reply) == (deadline ? -32002 : -32001));
            Check(node.AdmissionSnapshot.Active == 1 && rollout.GetHealth(gateway.LocalSessionId, contract) == expected);
        }
        finally { release.TrySetResult(); }
        while (node.AdmissionSnapshot.Active != 0) await Task.Delay(5, ct);
        Check(candidate.LabelCalls == 0 && rollout.GetHealth(gateway.LocalSessionId, contract) == expected);
    }
}
