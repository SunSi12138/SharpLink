using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // ExchangeAsync creates its timer after assigning the preference number.
    // The using scope ends after reading the reply but before delivering it.
    private sealed class PreferenceClock : TimeProvider
    {
        private int _thread;
        private bool _afterReply;
        private Action? _pause;

        internal Task<long> Start(PeerSession peer, CancellationToken token, bool afterReply, Action pause)
        {
            // Both endpoints share this runtime. Only the initiating stack
            // may arm the barrier, never an unrelated background timer.
            _thread = Environment.CurrentManagedThreadId;
            _afterReply = afterReply;
            _pause = pause;
            try { return peer.SetResponseCompressionAsync(false, token).AsTask(); }
            finally { _thread = 0; }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (_thread != Environment.CurrentManagedThreadId || _pause is not { } pause)
                return base.CreateTimer(callback, state, dueTime, period);
            _pause = null;
            if (!_afterReply) pause();
            var timer = base.CreateTimer(callback, state, dueTime, period);
            return _afterReply ? new PreferenceTimer(timer, pause) : timer;
        }

        private sealed class PreferenceTimer(ITimer timer, Action dispose) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public ValueTask DisposeAsync() => timer.DisposeAsync();
            public void Dispose()
            {
                timer.Dispose();
                dispose();
            }
        }
    }

    private sealed class PreferenceWire(byte origin)
    {
        private readonly ChangeJournal? _journal = ChangeJournal.Current;
        internal readonly TaskCompletionSource Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource GoAway = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<byte[]> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool? HoldReply;
        internal int Requests;

        internal async ValueTask<FlushResult> WriteAsync(byte direction, PipeWriter output, ReadOnlyMemory<byte> batch,
            CancellationToken token)
        {
            var pause = false;
            for (var bytes = batch.Span; !bytes.IsEmpty;)
            {
                var length = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
                var body = bytes.Slice(16, length);
                var kind = (PeerOp)bytes[1];
                if (kind == PeerOp.GoAway) GoAway.TrySetResult();
                if (kind == PeerOp.Control && bytes[2] == origin && BinaryPrimitives.ReadUInt16LittleEndian(body) == 6)
                {
                    var reply = direction != origin;
                    // Log the control envelope and revision only. Application payloads never enter the journal.
                    var transaction = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
                    if (!reply && length == 15)
                        _journal?.Step("preferenceRequest", new
                        {
                            direction,
                            transaction,
                            revision = BinaryPrimitives.ReadInt64LittleEndian(body[6..]),
                            enabled = body[14] != 0
                        });
                    if (reply && length >= 14)
                        _journal?.Step("preferenceReply", new
                        {
                            direction,
                            transaction,
                            status = BinaryPrimitives.ReadInt32LittleEndian(body[6..]),
                            revision = length == 22 ? BinaryPrimitives.ReadInt64LittleEndian(body[14..]) : (long?)null
                        });
                    if (reply) Reply.TrySetResult(body.ToArray());
                    else Interlocked.Increment(ref Requests);
                    if (HoldReply == reply && Held.TrySetResult()) pause = true;
                }
                bytes = bytes[(16 + length)..];
            }

            if (pause) await Resume.Task.WaitAsync(token);
            return await output.WriteAsync(batch, token);
        }
    }

    private sealed class PreferenceCase(SharpLinkNode receiver, SharpLinkNode sender, PeerSession peer,
        PreferenceClock clock, PreferenceWire wire, DownloadCompressionProbe provider, CancellationToken ct)
    {
        internal readonly PeerSession Peer = peer;
        internal readonly PreferenceWire Wire = wire;
        internal readonly CancellationToken Guard = ct;
        private int _compressed;

        internal Task StopAsync(bool remote = false)
            => (remote ? sender : receiver).StopAsync(TimeSpan.FromSeconds(15), Guard);

        internal async Task CheckStoppedAsync(Task stopping, bool remote = false)
        {
            await stopping.WaitAsync(Guard);
            await Peer.Completion.WaitAsync(Guard);
            ChangeJournal.Current?.Step("stopped", new
            {
                remote,
                Peer.State,
                Peer.ReservedStreamBytes,
                sender = sender.State,
                receiver = receiver.State
            });
            Check((remote ? sender : receiver).State == NodeState.Stopped &&
                (remote ? receiver : sender).State == NodeState.Running && receiver.Fault == null && sender.Fault == null,
                "Stopping one endpoint interrupted or faulted the other node.");
            Check(Peer.State == PeerSessionState.Closed && Peer.ReservedStreamBytes == 0,
                "Stop left the preference session or its stream reservations open.");
        }

        internal async Task<Task<long>> InterruptAsync(bool afterReply, CancellationToken token, Func<Task> interrupt)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Pause()
            {
                entered.SetResult();
                resume.Task.Wait(Guard);
            }
            var pending = Task.Run(() => clock.Start(Peer, token, afterReply, Pause), Guard);
            try
            {
                if (await Task.WhenAny(entered.Task, pending).WaitAsync(Guard) == pending) await pending;
                Check(entered.Task.IsCompletedSuccessfully && !pending.IsCompleted &&
                    Wire.Requests == (afterReply ? 1 : 0) && Wire.Reply.Task.IsCompletedSuccessfully == afterReply,
                    "The control did not pause on the intended side of the exchange.");
                ChangeJournal.Current?.Step("timerHeld", new
                {
                    afterReply,
                    Wire.Requests,
                    pending.IsCompleted,
                    reply = Wire.Reply.Task.IsCompletedSuccessfully
                });
                await interrupt();
                Check(!pending.IsCompleted, "The writer escaped the timer barrier.");
            }
            finally
            {
                ChangeJournal.Current?.Step("resumeTimer");
                resume.SetResult();
            }
            return pending;
        }

        // There is no public expectedRevision overload. Send the same wire
        // number through the real control path without advancing the local issuer.
        internal Task<byte[]> ReplayAsync(long revision, bool enabled)
            => Peer.QueryAsync(6, [.. I64(revision), (byte)(enabled ? 1 : 0)], Guard);

        internal async Task CheckPreferenceAsync(long revision, bool enabled)
        {
            ChangeJournal.Current?.Step("probe", new { revision, enabled });
            // Probe the actual encoder before a replay could repair a missing write.
            await using var stream = Download(1);
            await ReadAsync(stream, enabled);
            Check(!await stream.MoveNextAsync(), "The preference probe did not terminate.");
            await ExpectAsync<SharpLinkException>(() => ReplayAsync(revision, !enabled),
                error => error.Code == SharpLinkErrorCode.ProtocolViolation);
            Check((await ReplayAsync(revision, enabled)).SequenceEqual(I64(revision)) && Peer.IsActive,
                "An identical replay lost the effective revision.");
        }

        internal IAsyncEnumerator<byte[]> Download(int count)
            => Peer.GetProxy<ICompressionService>().DownloadBytesAsync(count, 4096).GetAsyncEnumerator(Guard);

        internal async Task ReadAsync(IAsyncEnumerator<byte[]> stream, bool compressed)
        {
            Check(await stream.MoveNextAsync() && stream.Current.Length == 4096 && stream.Current.All(b => b == 0x2a),
                "Unexpected download contents.");
            if (compressed) _compressed++;
            Check(provider.Decoded == _compressed && (_compressed == 0 || provider.Savings > 0),
                "The download ignored its captured response preference.");
            ChangeJournal.Current?.Step("download", new { provider.Decoded, provider.Savings, Peer.ReservedStreamBytes });
            CheckCapacity();
        }

        internal void CheckCapacity()
        {
            Check(sender.CompressionSnapshot == new NodeCompressionSnapshot(0, 0, 0, 0, _compressed, provider.Savings) &&
                receiver.CompressionSnapshot == default && Peer.ReservedStreamBytes == 0 &&
                sender.CompressionRevision == 0 && receiver.CompressionRevision == 0,
                "Session preferences changed node policy, lost compression totals or retained receive capacity.");
        }
    }

    private static async Task RunPreferenceCaseAsync(bool reverse, Func<PreferenceCase, Task> run)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var clock = new PreferenceClock();
        var provider = new DownloadCompressionProbe();
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .Configure(options => options.Compression.Providers.Add(provider)).Build();
        var frames = new PreferenceWire((byte)(reverse ? 1 : 0));
        var wire = new RecoveryWire { WriteBatch = frames.WriteAsync };
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire)).AllowAnonymous("api")
            .UseRuntimeContext(runtime).OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; }).Build();
        // Only the listener owns the accept queue. Disposing a dialer during
        // graceful stop must not complete that queue or fault the other node.
        await using var client = SharpLinkNode.CreateBuilder().Dial("dial", () => new RecoveryDialer(wire))
            .AllowAnonymous("dial").UseRuntimeContext(runtime).Build();
        var sender = reverse ? client : server;
        await using var registration = await sender.CreateServiceAsync<ICompressionService>(
            new CompressionService(), Expose.On(reverse ? "dial" : "api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("dial", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);
        var peer = reverse ? incoming : outgoing;
        Check(peer.CompressionProfile == provider.WireProfile, "Response compression was not negotiated.");
        var scenario = new PreferenceCase(reverse ? server : client, sender, peer, clock, frames, provider, ct);
        journal.Step("before", new
        {
            reverse,
            frames.Requests,
            peer.State,
            peer.ReservedStreamBytes,
            serverRevision = server.CompressionRevision,
            clientRevision = client.CompressionRevision
        });
        await run(scenario);
        scenario.CheckCapacity();
        journal.Step("after", new
        {
            frames.Requests,
            peer.State,
            peer.ReservedStreamBytes,
            provider.Decoded,
            provider.Savings,
            serverRevision = server.CompressionRevision,
            clientRevision = client.CompressionRevision
        });
    }
}
