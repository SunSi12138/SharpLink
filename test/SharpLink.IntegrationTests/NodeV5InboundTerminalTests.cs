using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private class HeldInbound : INodeV5Counter
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals;

        public async ValueTask<int> Add(int value, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task;
            return value;
        }

        public ValueTask<int> Sum(IAsyncEnumerable<int> first, IAsyncEnumerable<int> second,
            CancellationToken cancellationToken = default) => Add(42, cancellationToken);

        public async IAsyncEnumerable<int> Count(int count, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                yield return 7;
                yield return 8;
                yield return await Add(9, cancellationToken);
            }
            finally { Interlocked.Increment(ref Disposals); }
        }

        public async IAsyncEnumerable<int> Map(IAsyncEnumerable<int> items,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await using var reader = items.GetAsyncEnumerator(cancellationToken);
            Check(await reader.MoveNextAsync() && reader.Current == 1, "Missing duplex input.");
            await foreach (var item in Count(3, cancellationToken)) yield return item;
        }

        public async ValueTask Observe(int value) => await Add(value);
    }

    private sealed class HeldScope : HeldInbound, IAsyncDisposable
    {
        internal readonly TaskCompletionSource Disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource DisposeRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DisposeCalls;

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            Disposing.TrySetResult();
            return new(DisposeRelease.Task);
        }
    }

    private sealed class InboundMeasurements : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<string> _calls = new();
        private readonly ConcurrentQueue<string> _durations = new();
        private long _active;

        internal InboundMeasurements()
        {
            _listener.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == "SharpLink" &&
                    instrument.Name is "rpc.calls" or "rpc.duration" or "rpc.active.leases")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                if (instrument.Name == "rpc.active.leases") Interlocked.Add(ref _active, value);
                else Capture(_calls, tags);
            });
            _listener.SetMeasurementEventCallback<double>((_, _, tags, _) => Capture(_durations, tags));
            _listener.Start();
        }

        private static void Capture(ConcurrentQueue<string> results, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var fields = tags.ToArray().ToDictionary(x => x.Key, x => x.Value);
            if (Equals(fields["rpc.direction"], "inbound"))
                results.Enqueue($"{fields["rpc.kind"]}/{fields["rpc.outcome"]}");
        }

        internal long Active => Volatile.Read(ref _active);
        internal bool Recorded => !_durations.IsEmpty;
        internal void Verify(params string[] expected)
        {
            Check(_calls.SequenceEqual(expected) && _durations.SequenceEqual(expected),
                $"Expected inbound [{string.Join(", ", expected)}], got calls [{string.Join(", ", _calls)}], duration [{string.Join(", ", _durations)}].");
        }

        public void Dispose() => _listener.Dispose();
    }

    [Test]
    [NotInParallel]
    [Arguments(RpcMethodKind.Unary)]
    [Arguments(RpcMethodKind.ClientStreaming)]
    [Arguments(RpcMethodKind.ServerStreaming)]
    [Arguments(RpcMethodKind.DuplexStreaming)]
    public async Task InboundDeadlineSettlesBeforeTheCandidateReturns(RpcMethodKind kind)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(500);
        var pipe = "n5-held-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("in"), ct);
        var candidate = new HeldInbound();
        var rollout = await service.StageServiceAsync(candidate, cancellationToken: ct);
        var contract = service.LastChange.AffectedContracts.Single();
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(1, 100), cancellationToken: ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .ConfigureRuntime(b => b.UseTimeProvider(new ManualTimeProvider())).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("out", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var prefix = new List<int>();
        bool output = kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
        var source = new Counter(1);
        using var metrics = new InboundMeasurements();
        var pending = CallAsync();
        Retirement retirement;
        try
        {
            await candidate.Entered.Task.WaitAsync(ct);
            var session = server.Peers.Sessions.Single();
            clock.Advance(limit - TimeSpan.FromTicks(1));
            Check(!pending.IsCompleted, "Server deadline fired early.");
            clock.Advance(TimeSpan.FromTicks(1));
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3), ct),
                error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
            Check(prefix.SequenceEqual(output ? [7, 8] : Array.Empty<int>()), "Output prefix changed.");
            Check(rollout.GetHealth(session.SessionId, contract) == new RpcRolloutHealth(1, 1, true),
                "A visible deadline did not suspend the candidate.");
            metrics.Verify($"{kind}/deadline");
            Check(metrics.Active == 1 && server.AdmissionSnapshot.Active == 1 && candidate.Disposals == 0,
                "Physical execution ended while application code was blocked.");
            retirement = (await rollout.DiscardAsync(cancellationToken: ct)).Retirement;
            Check(!retirement.ReferencesReleased && retirement.RemainingCalls == 1 &&
                retirement.RemainingStreams == (kind == RpcMethodKind.Unary ? 0 : 1),
                "The old generation was released before execution ended.");
        }
        finally
        {
            candidate.Release.TrySetResult();
            // Observe the original call even when the bounded wait failed.
            try { await pending.WaitAsync(ct); }
            catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.DeadlineExceeded) { }
        }
        await retirement.WaitAsync(ct);
        while (metrics.Active != 0 || server.AdmissionSnapshot.Active != 0 || peer.ReservedStreamBytes != 0 ||
            server.Peers.Sessions.Single().ReservedStreamBytes != 0) await Task.Delay(1, ct);
        Check(candidate.Disposals == (output ? 1 : 0) && peer.IsActive, "An enumerator was not released exactly once.");
        metrics.Verify($"{kind}/deadline");
        Check(await proxy.Add(41, ct) == 42, "A late result affected the next call.");

        async Task CallAsync()
        {
            if (kind == RpcMethodKind.Unary) await proxy.Add(0, ct);
            else if (kind == RpcMethodKind.ClientStreaming) await proxy.Sum(source.Count(2, ct), source.Count(3, ct), ct);
            else
            {
                var items = kind == RpcMethodKind.ServerStreaming ? proxy.Count(3, ct) : proxy.Map(source.Count(2, ct), ct);
                await foreach (var value in items.WithCancellation(ct)) prefix.Add(value);
            }
        }
    }

    [Test]
    [NotInParallel]
    public async Task InboundSuccessfulTerminalDoesNotWaitForScopeDisposal()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(500);
        var pipe = "n5-scope-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("in"), ct);
        var candidate = new HeldScope();
        candidate.Release.SetResult();
        var rollout = await service.StageServiceAsync(_ => candidate, RpcLifetime.Call, cancellationToken: ct);
        var contract = service.LastChange.AffectedContracts.Single();
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(), cancellationToken: ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .ConfigureRuntime(b => b.UseTimeProvider(new ManualTimeProvider())).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("out", ct);
        using var metrics = new InboundMeasurements();
        try
        {
            var result = peer.GetProxy<INodeV5Counter>().Add(42, ct).AsTask();
            await candidate.Disposing.Task.WaitAsync(ct);
            Check(await result.WaitAsync(ct) == 42, "Scope disposal held the reply.");
            clock.Advance(limit);
            Check(server.AdmissionSnapshot.Active == 1 && metrics.Active == 1, "The active scope lost its lease.");
            Check(rollout.GetHealth(server.Peers.Sessions.Single().SessionId, contract) == new RpcRolloutHealth(1, 0, false),
                "A late timer replaced the successful reply.");
            metrics.Verify("Unary/ok");
        }
        finally { candidate.DisposeRelease.TrySetResult(); }
        while (metrics.Active != 0 || server.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        metrics.Verify("Unary/ok");
    }

    [Test]
    [NotInParallel]
    public async Task InboundOneWayDeadlineDoesNotReplyOrCountTowardRollout()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(500);
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .UseLimits(new() { CallTimeout = limit })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var candidate = new HeldInbound();
        var rollout = await service.StageServiceAsync(candidate, cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(1, 100), cancellationToken: ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, contract, "Observe");
        using var metrics = new InboundMeasurements();
        try
        {
            await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(42)]);
            await candidate.Entered.Task.WaitAsync(ct);
            clock.Advance(limit);
            guard.CancelAfter(TimeSpan.FromSeconds(3));
            while (!metrics.Recorded) await Task.Delay(1, ct);
            metrics.Verify("OneWay/deadline");
            Check(metrics.Active == 1 && rollout.GetHealth(peer.SessionId, contract.ContractId) == default,
                "An unresponsive notification released its lease or suspended the candidate.");
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
        }
        finally { candidate.Release.TrySetResult(); }
        await FinishInboundWireAsync(peer, wire, ct);
        Check(metrics.Active == 0 && node.AdmissionSnapshot.Active == 0, "Notification cleanup was not physical.");
        metrics.Verify("OneWay/deadline");
    }

    [Test]
    [NotInParallel]
    public async Task InboundQueuedDeadlineCountsWithoutAServiceLeaseOrHealthSample()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .UseLimits(new() { MaxCalls = 1, MaxQueuedCalls = 1 })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var candidate = new HeldInbound();
        var rollout = await service.StageServiceAsync(candidate, cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(), cancellationToken: ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, contract, "Add");
        using var metrics = new InboundMeasurements();
        try
        {
            await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(42)]);
            await candidate.Entered.Task.WaitAsync(ct);
            await wire.WriteAsync(4, 1, 2, [.. I64(0x1000001), .. I64(5_000_000), 0, 0, .. I32(17)]);
            while (node.AdmissionSnapshot.Queued != 1) await Task.Delay(1, ct);
            clock.Advance(TimeSpan.FromMilliseconds(500));
            (await wire.ReadAsync(5, 1, 2)).End([13, 0, 0, 0, 0, 0, 0, 0]);
            Check(metrics.Active == 1 && node.AdmissionSnapshot.Queued == 0 &&
                rollout.GetHealth(peer.SessionId, contract.ContractId) == default,
                "The expired waiter acquired a lease or contributed a health sample.");
            metrics.Verify("Unary/deadline");
        }
        finally { candidate.Release.TrySetResult(); }
        (await wire.ReadAsync(5, 1, 1)).End([.. new byte[8], .. I32(42)]);
        while (metrics.Active != 0) await Task.Delay(1, ct);
        Check(rollout.GetHealth(peer.SessionId, contract.ContractId) == new RpcRolloutHealth(1, 0, false),
            "The admitted request did not settle exactly once.");
        metrics.Verify("Unary/deadline", "Unary/ok");
    }

    [Test]
    [NotInParallel]
    public async Task InboundTerminalReflectsTemporaryResponseQueueExhaustion()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(ReplyLimits())
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var candidate = new HeldInbound();
        var rollout = await service.StageServiceAsync(candidate, cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(2, 100), cancellationToken: ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, contract, "Add");
        using var metrics = new InboundMeasurements();
        var pong = new byte[176];
        await wire.WriteAsync(14, 1, 1, pong);
        var blocked = await remote.Input.ReadAtLeastAsync(192, ct);
        try
        {
            await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(42)]);
            await candidate.Entered.Task.WaitAsync(ct);
            candidate.Release.TrySetResult();
            while (node.AdmissionSnapshot.Active != 0 || metrics.Active != 0) await Task.Delay(1, ct);
            Check(rollout.GetHealth(peer.SessionId, contract.ContractId) == new RpcRolloutHealth(1, 1, false),
                "An accepted handler with no reply capacity was counted as a success.");
            metrics.Verify("Unary/capacity");
        }
        finally
        {
            candidate.Release.TrySetResult();
            remote.Input.AdvanceTo(blocked.Buffer.Start);
        }
        (await wire.ReadAsync(15, 1, 1)).End(pong);
        (await wire.ReadAsync(5, 1, 1)).End([9, 0, 0, 0, 9, 0, 0, 0]);
        await wire.WriteAsync(14, 1, 2, [42]);
        (await wire.ReadAsync(15, 1, 2)).End([42]);
        metrics.Verify("Unary/capacity");
        Check(peer.IsActive && metrics.Active == 0, "Response pressure leaked the physical lease.");
    }

    [Test]
    [NotInParallel]
    public async Task InboundReplyOwnsCapacityBeforeNotifyingObservers()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(ReplyLimits())
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, contract, "Add");
        var reverse = peer.SetResponseCompressionAsync(false, ct).AsTask();
        (await wire.ReadAsync(16, 0, 1)).End([6, 0, 9, 0, 0, 0, .. I64(1), 0]);
        using var release = new ManualResetEventSlim();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == NodeTelemetry.ActivitySource,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (!Equals(activity.GetTagItem("rpc.direction"), "inbound")) return;
                stopped.TrySetResult();
                release.Wait(ct);
            }
        };
        ActivitySource.AddActivityListener(listener);
        var challenge = new byte[176];
        try
        {
            await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(41)]);
            await stopped.Task.WaitAsync(ct);
            // The competing Pong needs all 192 bytes. Its arrival must not
            // steal the reply's reservation during the observer callback.
            await wire.WriteAsync(14, 1, 1, challenge);
            await wire.QueryAsync(0, 1, 6, [.. new byte[8], .. I64(1)]);
            Check(await reverse.WaitAsync(TimeSpan.FromSeconds(3), ct) == 1,
                "A terminal callback held the writer lock or blocked control receipt.");
            bool visible = remote.Input.TryRead(out var read);
            if (visible) remote.Input.AdvanceTo(read.Buffer.Start);
            Check(!visible, "The reply or a competing full-size Pong was published before the terminal settled.");
        }
        finally
        {
            release.Set();
            await reverse;
        }
        (await wire.ReadAsync(5, 1, 1)).End([.. new byte[8], .. I32(42)]);
        (await wire.ReadAsync(15, 1, 1)).End(challenge);
        Check(peer.IsActive, "The reserved reply was not transferred into the queue.");
    }

    private sealed class HeldReply(bool disposing, bool writeHeaders) : IResponseMetadataProbe, IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals;
        internal SharpLinkCallContextValue Context;
        private static SharpLinkMetadata Metadata => new(new KeyValuePair<string, string>("tag", "ok"));

        public ValueTask<int> EchoAsync(int value, SharpLinkCallContextValue context = default)
            => throw new NotSupportedException();

        public ValueTask AcknowledgeAsync(SharpLinkCallContextValue context = default)
        {
            Context = context;
            if (writeHeaders) context.SetResponseHeaders(Metadata);
            Entered.TrySetResult();
            return new(Release.Task);
        }

        public IAsyncEnumerable<int> DownloadAsync(SharpLinkCallContextValue context = default)
        {
            Context = context;
            context.SetResponseTrailers(Metadata);
            return this;
        }

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public int Current { get; private set; }

        public async ValueTask<bool> MoveNextAsync()
        {
            if (++Current <= 3) return true;
            if (disposing) return false;
            Entered.TrySetResult();
            await Release.Task;
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            if (!disposing) return;
            Entered.TrySetResult();
            await Release.Task;
        }
    }

    [Test]
    [Arguments("headers")]
    [Arguments("late")]
    [Arguments("move")]
    [Arguments("dispose")]
    public async Task InboundDeadlineFollowsTheCommittedPrefixAndPreservesMetadata(string stage)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(500);
        var requests = new Pipe();
        var replies = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .UseLimits(new() { CallTimeout = limit })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        var unary = stage is "headers" or "late";
        var held = new HeldReply(stage == "dispose", stage == "headers");
        await using var service = await node.CreateServiceAsync<IResponseMetadataProbe>(held, Expose.On("wire"), ct);
        var contract = node.ResolveContract(typeof(IResponseMetadataProbe)).Contract;
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, contract, unary ? "AcknowledgeAsync" : "DownloadAsync");
        try
        {
            await wire.WriteAsync(4, 1, 1, I64(0x1000001));
            if (!unary)
            {
                await wire.WriteAsync(9, 1, 1, [0, 0]);
                (await wire.ReadAsync(7, 1, 1)).End([0, 0, .. I32(1)]);
                await wire.WriteAsync(9, 1, 1, [0, 0, 4, 0]);
                if (stage == "dispose")
                {
                    (await wire.ReadAsync(7, 1, 1)).End([0, 0, .. I32(2)]);
                    (await wire.ReadAsync(7, 1, 1)).End([0, 0, .. I32(3)]);
                    (await wire.ReadAsync(8, 1, 1)).End([0, 0]);
                }
            }
            await held.Entered.Task.WaitAsync(ct);
            clock.Advance(limit);
            guard.CancelAfter(TimeSpan.FromSeconds(3));
            if (stage == "move")
            {
                // Both items are committed and the producer is blocked inside
                // the same credit window. No more credit or MoveNext is needed.
                (await wire.ReadAsync(7, 1, 1)).End([0, 0, .. I32(2)]);
                (await wire.ReadAsync(7, 1, 1)).End([0, 0, .. I32(3)]);
            }
            (await wire.ReadAsync(5, 1, 1)).End(stage == "late" ? [13, 0, 0, 0, 0, 0, 0, 0]
                : [13, 0, 0, 0, 0, 0, 1, 0, 3, .. "tag"u8, 2, .. "ok"u8]);
            Check(node.AdmissionSnapshot.Active == 1, "Deadline released a live execution.");
            await ExpectAsync<InvalidOperationException>(() =>
            {
                if (unary) held.Context.SetResponseHeaders(new SharpLinkMetadata(new KeyValuePair<string, string>("x", "late")));
                else held.Context.SetResponseTrailers(new SharpLinkMetadata());
                return Task.CompletedTask;
            }, _ => true);
        }
        finally { held.Release.TrySetResult(); }
        while (node.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        Check(held.Disposals == (unary ? 0 : 1), "Late disposal was repeated or skipped.");
        await FinishInboundWireAsync(peer, wire, ct);
    }

    private static async Task BindInboundAsync(WirePeer wire, SharpLinkGeneratedContractDescriptor contract, string name)
    {
        var method = contract.Methods.Single(m => m.Name == name);
        await wire.WriteAsync(2, 1, 1, WireView(contract.ContractId, method));
        (await wire.ReadAsync(3, 1, 1)).End([.. new byte[8], .. MethodBytes(method), .. I64(0x1000001)]);
    }

    private static async Task FinishInboundWireAsync(PeerSession peer, WirePeer wire, CancellationToken ct)
    {
        var drain = peer.InitiateGoAwayAsync(ct).AsTask();
        (await wire.ReadAsync(10, 1, 0)).End(I64(1));
        await wire.WriteAsync(10, 0, 0, I64(0));
        (await wire.ReadAsync(11, 1, 0)).End([]);
        await wire.WriteAsync(11, 0, 0, []);
        await drain.WaitAsync(ct);
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InboundAdmissionObserverDoesNotBlockControlReads(bool reject)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(new ManualTimeProvider()))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        await node.UpdateAdmissionAsync(new(1, 1, 1, 1, MaxCallsPerSecond: 1), cancellationToken: ct);
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, contract, "Add");
        byte[] body = [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(41)];
        byte[] ok = [.. new byte[8], .. I32(42)];
        if (reject)
        {
            await wire.WriteAsync(4, 1, 1, body);
            (await wire.ReadAsync(5, 1, 1)).End(ok);
            while (node.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        }
        var reverse = peer.SetResponseCompressionAsync(false, ct).AsTask();
        (await wire.ReadAsync(16, 0, 1)).End([6, 0, 9, 0, 0, 0, .. I64(1), 0]);
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, owner) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name == "rpc.queue.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            if (!tags.ToArray().Any(tag => tag.Key == "rpc.stage" && Equals(tag.Value, "admission"))) return;
            Interlocked.Increment(ref count);
            entered.TrySetResult(seconds);
            resume.Wait(ct);
        });
        listener.Start();
        var id = reject ? 2 : 1;
        try
        {
            await wire.WriteAsync(4, 1, id, body);
            Check(await entered.Task.WaitAsync(ct) >= 0, "Invalid admission duration.");
            await wire.WriteAsync(14, 1, 1, [42]);
            await wire.QueryAsync(0, 1, 6, [.. new byte[8], .. I64(1)]);
            Check(await reverse.WaitAsync(TimeSpan.FromSeconds(3), ct) == 1, "The control query failed.");
            (await wire.ReadAsync(15, 1, 1)).End([42]);
        }
        finally
        {
            resume.Set();
            // A bounded observer can time out before the reader resumes.
            // Always settle the actual query before shutting down the peer.
            await reverse;
        }
        (await wire.ReadAsync(5, 1, id)).End(reject ? [9, 0, 0, 0, 5, 0, 0, 0, 1] : ok);
        Check(peer.IsActive && count == 1, "Admission was measured more than once.");
    }
}
