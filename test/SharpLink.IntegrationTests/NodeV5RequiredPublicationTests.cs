using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Pause after the forward BindAck or while delivering the callback BindAck.
    // Neither side has published the session at either barrier.
    private sealed class RequiredPublicationDialer(RecoveryWire wire, bool callback = false) : IClientTransportFactory
    {
        private readonly bool _callback = callback;
        internal readonly TaskCompletionSource BeforeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => new GatedEnd(await wire.ConnectAsync(cancellationToken), this);

        public ValueTask DisposeAsync() => default;

        private sealed class GatedEnd(ITransportConnection connection, RequiredPublicationDialer gate) : ITransportConnection
        {
            public string Id => connection.Id;
            public EndPoint? LocalEndPoint => connection.LocalEndPoint;
            public EndPoint? RemoteEndPoint => connection.RemoteEndPoint;
            public PipeReader Input => connection.Input;
            public PipeWriter Output { get; } = new ReadyWriter(connection.Output, gate);
            public ValueTask DisposeAsync() => connection.DisposeAsync();
        }

        private sealed class ReadyWriter(PipeWriter output, RequiredPublicationDialer gate) : PipeWriter
        {
            private readonly ArrayBufferWriter<byte> _buffer = new();

            public override Memory<byte> GetMemory(int sizeHint = 0) => _buffer.GetMemory(sizeHint);
            public override Span<byte> GetSpan(int sizeHint = 0) => _buffer.GetSpan(sizeHint);
            public override void Advance(int bytes) => _buffer.Advance(bytes);
            public override void CancelPendingFlush() => output.CancelPendingFlush();
            public override void Complete(Exception? exception = null) => output.Complete(exception);

            public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            {
                var bytes = _buffer.WrittenMemory;
                var pause = gate._callback ? bytes.Length >= 16 && bytes.Span[1] == (byte)PeerOp.BindAck :
                    bytes.Length == 22 && bytes.Span[1] == (byte)PeerOp.Control && bytes.Span[16..] is [3, 0, 0, 0, 0, 0];
                if (pause && gate.BeforeReady.TrySetResult())
                    await gate.Resume.Task.WaitAsync(cancellationToken);
                var result = await output.WriteAsync(bytes, cancellationToken);
                _buffer.Clear();
                return result;
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WithdrawalAcrossListenerReadyFlushRespectsThePublicationBoundary(bool withdrawBeforePublish)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var delivered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new RecoveryWire();
        wire.WriteBatch = async (direction, output, bytes, token) =>
        {
            // Deliver the listener's Ready in full before allowing FlushAsync to return.
            var ready = direction == 1 && bytes.Length == 22 && bytes.Span[1] == (byte)PeerOp.Control &&
                bytes.Span[16..] is [3, 0, 0, 0, 0, 0];
            var result = await output.WriteAsync(bytes, token);
            if (ready && delivered.TrySetResult(token)) await resume.Task.WaitAsync(token);
            return result;
        };
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire)).AllowAnonymous("api")
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .AllowAnonymous("hub").RequireContract<INodeV5Counter>("hub").Build();
        await using var first = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));

        var pending = client.ConnectAsync("hub", ct);
        PeerSession peer;
        BoundRoutes grant;
        CancellationToken readyToken;
        try
        {
            readyToken = await delivered.Task.WaitAsync(ct);
            peer = await pending.WaitAsync(ct);
            var contract = client.ResolveContract(typeof(INodeV5Counter)).Contract;
            grant = await peer.Bind(new(contract.ContractId, default, contract.Methods)).WaitAsync(ct);
            Check(peer.IsActive && !grant.Retired && server.RegisteredSessionCount == 0,
                "The listener published before its final Ready flush returned.");
            if (withdrawBeforePublish) await first.DisposeAsync();
        }
        finally { resume.TrySetResult(); }

        if (withdrawBeforePublish)
        {
            await peer.Completion.WaitAsync(ct);
            Check(readyToken.CanBeCanceled && !readyToken.IsCancellationRequested,
                "The handshake timed out or was cancelled before the listener rechecked its grant.");
            Check(peer.State == PeerSessionState.Closed && client.RegisteredSessionCount == 0 &&
                server.RegisteredSessionCount == 0 && !wire.Accepted.Reader.TryPeek(out _),
                "The listener kept a grant withdrawn during its final flush.");
        }
        else
        {
            var incoming = await wire.Accepted.Reader.ReadAsync(ct);
            var invalidated = peer.SchemaCatalogChanged;
            await first.DisposeAsync();
            await invalidated.WaitAsync(ct);
            Check(grant.Retired && peer.IsActive && incoming.IsActive,
                "A published grant must be retired on the live session.");
            await ExpectAsync<SharpLinkException>(() => client.ConnectAsync("hub", ct),
                e => e.Code == SharpLinkErrorCode.NotFound);
        }

        await using var next = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        var active = await client.ConnectAsync("hub", ct);
        Check(ReferenceEquals(active, peer) == !withdrawBeforePublish &&
            await active.GetProxy<INodeV5Counter>().Add(40, ct) == 42,
            "A fresh grant was not obtained on the expected session.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RequiredGrantWithdrawnBeforeListenerReadyCannotPublishEitherPeer(bool requireCallback)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var wire = new RecoveryWire();
        var dialer = new RequiredPublicationDialer(wire);
        var connected = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire)).AllowAnonymous("api")
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; });
        if (requireCallback) listener.RequireContract<INodeV5Counter>("api");
        await using var server = listener.Build();
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => dialer).AllowAnonymous("hub")
            .RequireContract<INodeV5Counter>("hub")
            .OnPeerConnected(peer => { connected.TrySetResult(peer); return default; }).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        await Task.WhenAll(client.StartAsync(ct), server.StartAsync(ct));

        var pending = client.ConnectAsync("hub", ct);
        try
        {
            await dialer.BeforeReady.Task.WaitAsync(ct);
            Check(!pending.IsCompleted && client.RegisteredSessionCount == 0 && server.RegisteredSessionCount == 0,
                "A session was published before either Ready was delivered.");
            var removed = await service.RemoveServiceAsync(cancellationToken: ct);
            await removed.Retirement.WaitAsync(ct);
        }
        finally { dialer.Resume.TrySetResult(); }

        await ExpectAsync<Exception>(() => pending, e => !ct.IsCancellationRequested && e is IOException or SharpLinkException);
        Check(!connected.Task.IsCompleted && !wire.Accepted.Reader.TryPeek(out _) &&
              client.RegisteredSessionCount == 0 && server.RegisteredSessionCount == 0,
            "A peer observed a stale required grant as ready.");

        // A fresh handshake must be able to bind the new registration in both directions.
        await using var next = await server.CreateServiceAsync<INodeV5Counter>(new Counter(3), Expose.On("api"), ct);
        await using var outgoing = await client.ConnectAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);
        Check(ReferenceEquals(outgoing, await connected.Task.WaitAsync(ct)) &&
              await outgoing.GetProxy<INodeV5Counter>().Add(39, ct) == 42 &&
              await incoming.GetProxy<INodeV5Counter>().Add(40, ct) == 42,
            "The failed handshake leaked into the next publication.");
    }

    [Test]
    [Arguments(false, 100, 0)]
    [Arguments(false, 0, 100)]
    [Arguments(true, 100, 0)]
    [Arguments(true, 0, 100)]
    [Arguments(false, 100, 100)]
    [Arguments(true, 100, 100)]
    public async Task RequiredGrantRechecksWeightBeforePublication(bool reverse, int initial, int final)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var wire = new RecoveryWire();
        var dialer = new RequiredPublicationDialer(wire, reverse);
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire)).AllowAnonymous("api")
            .RequireContract<INodeV5Counter>("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => dialer).AllowAnonymous("hub")
            .RequireContract<INodeV5Counter>("hub").Build();
        await using var forward = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        var rollout = await (reverse ? callback : forward).StageServiceAsync(new Counter(3), cancellationToken: ct);
        await rollout.SetWeightAsync(initial, cancellationToken: ct);
        await using var other = await (reverse ? client : server).CreateServiceAsync<IObservedRead>(
            new ObservedRead(), Expose.On(reverse ? "hub" : "api"), ct);
        var unrelated = await other.StageServiceAsync(new ObservedRead(), cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));

        var pending = client.ConnectAsync("hub", ct);
        try
        {
            await dialer.BeforeReady.Task.WaitAsync(ct);
            Check(!pending.IsCompleted && client.RegisteredSessionCount == 0 && server.RegisteredSessionCount == 0,
                "The weight change missed the provisional grant.");
            if (initial == final) await unrelated.SetWeightAsync(100, cancellationToken: ct);
            else await rollout.SetWeightAsync(final, cancellationToken: ct);
        }
        finally { dialer.Resume.TrySetResult(); }

        if (initial != final)
        {
            // The listener can already have sent its Ready when the dialer
            // rejects a stale callback grant at its final publication check.
            await ExpectAsync<Exception>(() => pending, e => !ct.IsCancellationRequested &&
                (reverse ? e is SharpLinkException { Code: SharpLinkErrorCode.RouteRetired } : e is IOException or SharpLinkException));
            Check((reverse ? client : server).RegisteredSessionCount == 0,
                "The publisher admitted a session with a stale weight.");
            if (reverse) return;
            pending = client.ConnectAsync("hub", ct);
        }
        await using var outgoing = await pending.WaitAsync(ct);
        while (server.Peers.Sessions.Count != 1) await Task.Delay(1, ct);
        var incoming = server.Peers.Sessions.Single();
        Check(await outgoing.GetProxy<INodeV5Counter>().Add(0, ct) == (!reverse && final == 100 ? 3 : 1) &&
              await incoming.GetProxy<INodeV5Counter>().Add(0, ct) == (reverse && final == 100 ? 3 : 2),
            "The ready session retained an obsolete weighted binding or changed the opposite direction.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StopFromHandshakeClockPreventsReadyOrPublication(bool stopDialer)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        var wire = new RecoveryWire();
        var dialer = new RequiredPublicationDialer(wire);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", expiresAt: DateTimeOffset.MaxValue))));
        var listener = SharpLinkNode.CreateBuilder().Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire));
        var caller = SharpLinkNode.CreateBuilder().Dial("hub", () => dialer);
        if (stopDialer)
        {
            caller.Authenticate("hub", verifier).ConfigureRuntime(runtime => runtime.UseTimeProvider(clock));
            listener.AllowAnonymous("api");
        }
        else
        {
            listener.Authenticate("api", verifier).ConfigureRuntime(runtime => runtime.UseTimeProvider(clock));
            caller.AllowAnonymous("hub");
        }
        await using var server = listener.Build();
        await using var client = caller.Build();
        await Task.WhenAll(client.StartAsync(ct), server.StartAsync(ct));
        var pending = client.ConnectAsync("hub", ct);
        var target = stopDialer ? client : server;
        Task? stopping = null;
        try
        {
            await dialer.BeforeReady.Task.WaitAsync(ct);
            // The dialer's next sample is at publication. The listener's
            // next sample is before its Ready. Neither side has any grants.
            clock.OnUtcNow = () => stopping = target.StopAsync(TimeSpan.Zero);
        }
        finally { dialer.Resume.TrySetResult(); }

        await ExpectAsync<Exception>(() => pending, e => !ct.IsCancellationRequested &&
            (stopDialer ? e is OperationCanceledException : e is IOException or SharpLinkException));
        await stopping!.WaitAsync(ct);
        Check(target.State == NodeState.Stopped && target.RegisteredSessionCount == 0,
            "Handshake continued after its clock stopped the node.");
    }
}
