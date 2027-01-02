namespace SharpLink;

/// <summary>Owns one explicit service catalog and both directions of every attached session.</summary>
public sealed partial class SharpLinkNode : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly FrozenDictionary<string, NodeEndpoint> _endpoints;
    private readonly NodeEndpoint[] _startup;
    private readonly Dictionary<string, IServerTransportListener> _listeners = [];
    private readonly Dictionary<string, IClientTransportFactory> _dialers = [];
    private readonly Dictionary<string, Task<PeerSession>> _connecting = [];
    private readonly Dictionary<string, PeerSession> _sessions = [];
    private readonly HashSet<Task> _workers = [];
    private readonly CancellationTokenSource _stopping = new();
    // Unlike listener shutdown, interrupting calls waits for the shared grace
    // period. This also reaches previously retired chains without a session.
    private readonly CancellationTokenSource _interruptInterceptors = new();
    internal CancellationToken InterceptorShutdown => _interruptInterceptors.Token;
    // Displaced generations can outlive both the active catalog and the bounded
    // change history. Keep only their counters until no calls remain.
    private readonly List<DrainCounter> _retiringCalls = [];
    private readonly Func<PeerSession, ValueTask>[] _observers;
    private readonly bool _ownsRuntime;
    private readonly IServiceProvider _services;
    private volatile NodeState _state;
    private Task? _start, _stop, _dispose;
    // A failed handshake can leave a transport pending asynchronous disposal.
    private int _handshakes, _discardingConnections;
    private sealed class NoServices : IServiceProvider { public object? GetService(Type serviceType) => null; }

    internal SharpLinkNode(SharpLinkRuntimeContext runtime, bool ownsRuntime,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests, Dictionary<string, NodeEndpoint> endpoints,
        NodeLimits limits, IServiceProvider? services, Func<PeerSession, ValueTask>[] observers)
    {
        RuntimeContext = runtime;
        _ownsRuntime = ownsRuntime;
        _staticManifests = manifests;
        _endpoints = endpoints.ToFrozenDictionary();
        _startup = [.. endpoints.Values];
        Limits = limits;
        _policy = new(limits.MaxCalls, limits.MaxCallsPerContract, limits.MaxCallsPerMethod,
            limits.MaxCallsPerIdentity, limits.MaxQueuedCalls);
        _services = services ?? new NoServices();
        _observers = observers;
        Peers = new(this);
    }

    /// <summary>Starts an independent node configuration.</summary>
    public static SharpLinkNodeBuilder CreateBuilder() => new();
    /// <summary>Gets the runtime shared by every endpoint and direction.</summary>
    public SharpLinkRuntimeContext RuntimeContext { get; }
    /// <summary>Gets the configured node and session quotas.</summary>
    public NodeLimits Limits { get; }
    /// <summary>Gets the current lifecycle state.</summary>
    public NodeState State => _state;
    /// <summary>Gets the original lifecycle failure when present.</summary>
    public Exception? Fault { get; private set; }
    /// <summary>Gets the local peer directory.</summary>
    public PeerDirectory Peers { get; }
    internal TimeProvider Clock => RuntimeContext.TimeProvider;

    /// <summary>Returns the transport address of a started listener.</summary>
    public EndPoint? GetLocalEndPoint(string name)
    {
        IServerTransportListener listener;
        lock (_gate) listener = _listeners[name];
        return listener.LocalEndPoint;
    }

    /// <summary>Starts all listeners once and opens admission after successful preparation.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_state == NodeState.Created)
            {
                _state = NodeState.Starting;
                _start = Task.Run(StartCoreAsync);
            }
            if (_state is NodeState.Stopped or NodeState.Draining)
                throw new InvalidOperationException("A stopped node cannot be restarted.");
            return _state == NodeState.Faulted ? AfterFailureAsync(_start!, Fault!, cancellationToken)
                : _start!.WaitAsync(cancellationToken);
        }

        static async Task AfterFailureAsync(Task startup, Exception failure, CancellationToken token)
        {
            // Startup itself may have failed with more details from rollback.
            // A later accept failure must not replay the earlier successful start.
            await startup.WaitAsync(token).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    private async Task StartCoreAsync()
    {
        var prepared = new List<IAsyncDisposable>();
        try
        {
            var listeners = new Dictionary<string, IServerTransportListener>();
            var dialers = new Dictionary<string, IClientTransportFactory>();
            foreach (var endpoint in _startup)
            {
                var name = endpoint.Name;
                _stopping.Token.ThrowIfCancellationRequested();
                if (endpoint.Listen != null)
                {
                    var listener = await endpoint.Listen(_stopping.Token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("Null transport listener.");
                    prepared.Add(listener);
                    listeners.Add(name, listener);
                }
                if (endpoint.Dial != null)
                {
                    var dialer = endpoint.Dial() ?? throw new InvalidOperationException("Null transport factory.");
                    prepared.Add(dialer);
                    dialers.Add(name, dialer);
                }
            }
            lock (_gate)
            {
                if (_state != NodeState.Starting) throw new OperationCanceledException("Start interrupted by Stop.");
                foreach (var (key, value) in listeners) _listeners.Add(key, value);
                foreach (var (key, value) in dialers) _dialers.Add(key, value);
                _state = NodeState.Running;
                foreach (var (key, value) in listeners)
                    _workers.Add(Task.Run(() => AcceptAsync(_endpoints[key], value)));
            }
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (_state == NodeState.Starting)
                {
                    Fault = error;
                    _state = NodeState.Faulted;
                    _ = BeginStop(TimeSpan.Zero);
                }
            }
            List<Exception>? failures = null;
            foreach (var resource in prepared.AsEnumerable().Reverse())
                try { await resource.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { (failures ??= [error]).Add(cleanup); }
            if (failures != null) throw new AggregateException("Node startup and rollback failed.", failures);
            throw;
        }
    }

    private async Task AcceptAsync(NodeEndpoint endpoint, IServerTransportListener listener)
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                var connection = await listener.AcceptAsync(_stopping.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_state == NodeState.Running && TryReserve())
                    {
                        _workers.RemoveWhere(t => t.IsCompleted);
                        _workers.Add(Task.Run(async () =>
                        {
                            try { await OpenAsync(endpoint, connection, false).ConfigureAwait(false); }
                            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Peer rejected: {0}", ex.GetType().Name); }
                        }));
                        continue;
                    }
                    // The listener has already delivered a physical transport.
                    // Even a refusal before negotiation owns it until cleanup.
                    ++_discardingConnections;
                }
                try { await connection.DisposeAsync().ConfigureAwait(false); }
                finally { lock (_gate) --_discardingConnections; }
            }
            catch (Exception) when (_stopping.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is AuthenticationException or SocketException or System.IO.IOException or TimeoutException)
            {
                await Task.Delay(20).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_state == NodeState.Running)
                    {
                        Fault = ex;
                        _state = NodeState.Faulted;
                        _ = BeginStop(TimeSpan.Zero);
                    }
                }
                return;
            }
        }
    }

    private bool TryReserve()
    {
        if (_handshakes >= Limits.MaxHandshakes)
        {
            _rejections = _rejections with { Handshake = _rejections.Handshake + 1 };
            return false;
        }
        if (_handshakes + _discardingConnections + _sessions.Count >= Limits.MaxSessions)
        {
            _rejections = _rejections with { Session = _rejections.Session + 1 };
            return false;
        }
        ++_handshakes;
        return true;
    }

    /// <summary>Reuses an active session or joins a shared connection attempt.</summary>
    public Task<PeerSession> ConnectAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PeerSession? active;
        DateTimeOffset? now = null;
        while (true)
        {
            lock (_gate)
            {
                if (now.HasValue) cancellationToken.ThrowIfCancellationRequested();
                if (_state != NodeState.Running) throw new InvalidOperationException("Start the node before dialing.");
                if (!_dialers.TryGetValue(name, out var factory)) throw new ArgumentException("Unknown dialer.", nameof(name));
                if (now.HasValue || !NeedsSessionClock(name))
                {
                    active = _sessions.Values.FirstOrDefault(s => s.EndpointName == name && s.IsActiveAt(now));
                    if (active == null) return JoinDial(name, factory, cancellationToken);
                    break;
                }
            }
            // The clock may cancel the caller, stop the node or change the session set.
            now = Clock.GetUtcNow();
        }
        // A cached binding may verify synchronously, including another expiry check.
        return _endpoints[name].RequiredContracts is { Length: > 0 } required
            ? active.VerifyRequiredAsync(required, cancellationToken) : Task.FromResult(active);
    }

    // Called under _gate, in the same check that found no reusable session.
    private Task<PeerSession> JoinDial(string name, IClientTransportFactory factory, CancellationToken cancellationToken)
    {
        if (!_connecting.TryGetValue(name, out var pending))
        {
            if (!TryReserve()) throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Handshake capacity.");
            pending = Task.Run(async () =>
            {
                try { return await DialAsync(name, factory, default).ConfigureAwait(false); }
                finally { lock (_gate) _connecting.Remove(name); }
            });
            _connecting.Add(name, pending);
            // Every waiter can cancel before the dial fails and leaves the shutdown snapshot.
            _ = pending.ContinueWith(static t => { _ = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        return pending.WaitAsync(cancellationToken);
    }

    /// <summary>Opens an additional independent session even if this target already has a ready session.</summary>
    public Task<PeerSession> OpenSessionAsync(string name, CancellationToken cancellationToken = default)
        => OpenSessionAsync(name, null, cancellationToken);

    internal Task<PeerSession> OpenSessionAsync(string name, TargetPool? pool, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_state != NodeState.Running) throw new InvalidOperationException("Start the node before dialing.");
            if (!_dialers.TryGetValue(name, out var factory)) throw new ArgumentException("Unknown dialer.", nameof(name));
            if (!TryReserve()) throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Handshake capacity.");
            pool?.StartDial();
            var worker = Task.Run(() => DialAsync(name, factory, cancellationToken, pool));
            _workers.RemoveWhere(t => t.IsCompleted);
            _workers.Add(worker);
            return worker;
        }
    }

    // Called under _gate at the same boundary as the node-wide handshake count.
    private void EndHandshake(TargetPool? pool)
    {
        --_handshakes;
        pool?.EndDial();
    }

    private async Task<PeerSession> DialAsync(string name, IClientTransportFactory factory, CancellationToken token,
        TargetPool? pool = null)
    {
        DeadlineCancellation? linked = null;
        ITransportConnection connection;
        try
        {
            linked = new(Limits.HandshakeTimeout, Clock, token, _stopping.Token);
            connection = await factory.ConnectAsync(linked.Token).ConfigureAwait(false);
        }
        catch
        {
            // No transport to clean up. OpenAsync takes ownership only after Connect succeeds.
            lock (_gate) EndHandshake(pool);
            linked?.Dispose();
            throw;
        }
        using (linked)
            return await OpenAsync(_endpoints[name], connection, true, linked.Token, pool).ConfigureAwait(false);
    }

    // A terminal rejection can still have a reply to deliver. Both the
    // protocol and the outer cleanup report that decision, even if writing
    // the reply fails. They share this one transition per transport.
    internal sealed class HandshakeAdmission(SharpLinkNode node, TargetPool? pool)
    {
        private bool _rejected;

        // Only an interrupted handshake write can leave a partial frame.
        // A simultaneous read failure may be the error reported to the caller.
        internal Exception? InterruptedWrite { get; set; }

        internal void Reject()
        {
            lock (node._gate)
            {
                if (_rejected) return;
                _rejected = true;
                node.EndHandshake(pool);
                ++node._discardingConnections;
            }
        }
    }

    private async Task<PeerSession> OpenAsync(NodeEndpoint endpoint, ITransportConnection connection, bool dialer,
        CancellationToken token = default, TargetPool? pool = null)
    {
        DeadlineCancellation? linked = null;
        var admission = new HandshakeAdmission(this, pool);
        PeerSession session;
        try
        {
            linked = new(Limits.HandshakeTimeout, Clock, token, _stopping.Token);
            if (connection is ITransportSecurityHandshake handshake)
                await handshake.AuthenticateAsync(linked.Token).ConfigureAwait(false);
            session = await PeerSession.NegotiateAsync(this, endpoint, connection, dialer, admission, linked.Token).ConfigureAwait(false);
            CheckReady(session, linked.Token, publishing: true, pool);
        }
        catch
        {
            // Return only the handshake permit. Cleanup can block or fail, and still
            // owns one connection until DisposeAsync finishes in either direction.
            admission.Reject();
            try
            {
                linked?.Dispose();
                if (admission.InterruptedWrite is { } failure && connection is IQuiescentPumpFaultDisposal output)
                    await output.DisposeAfterPumpFaultAsync(failure).ConfigureAwait(false);
                else
                    await connection.DisposeAsync().ConfigureAwait(false);
            }
            finally { lock (_gate) --_discardingConnections; }
            throw;
        }
        using (linked)
        {
            session.StartExpiry();
            SessionsChanged();
            foreach (var observer in _observers)
                _ = Task.Run(async () =>
                {
                    try { await observer(session).ConfigureAwait(false); }
                    catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Peer observer failed: {0}", ex); }
                });
            return session;
        }
    }

    // A custom clock can stop the node or change a registration. Read it
    // before taking _gate. A null sample leaves system time to the locked check.
    internal DateTimeOffset? SampleExpiryClock(PeerSession session)
        => SampleExpiryClock(session.Authentication);

    private DateTimeOffset? SampleExpiryClock(SharpLinkAuthenticationContext? auth)
        => auth?.ExpiresAt != null && !ReferenceEquals(Clock, TimeProvider.System)
            ? Clock.GetUtcNow() : null;

    // A BindAck is provisional. A catalog change during the other end's turn
    // is not delivered to this session yet, as it is still outside _sessions.
    internal void CheckReady(PeerSession session, CancellationToken token, bool publishing, TargetPool? pool = null)
    {
        token.ThrowIfCancellationRequested();
        var now = SampleExpiryClock(session);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_state != NodeState.Running) throw new OperationCanceledException();
            if (session.Authentication?.ExpiresAt != null) now ??= TimeProvider.System.GetUtcNow();
            session.CheckNegotiatedRoutes(publishing, now);
            if (!publishing) return;
            _sessions.Add(session.SessionId, session);
            // Transfer the connection from negotiation to the directory atomically.
            session.Start();
            EndHandshake(pool);
        }
    }

    // Includes draining and closed sessions until their transport and business cleanup detach them.
    internal int RegisteredSessionCount
    {
        get { lock (_gate) return _sessions.Count; }
    }

    // Called under _gate. No application clock is needed for non-expiring peers.
    private bool NeedsSessionClock(string? endpoint)
    {
        if (ReferenceEquals(Clock, TimeProvider.System)) return false;
        foreach (var session in _sessions.Values)
            if ((endpoint == null || endpoint == session.EndpointName) && session.State == PeerSessionState.Active &&
                session.Authentication?.ExpiresAt != null) return true;
        return false;
    }

    internal PeerSession[] Snapshot()
    {
        lock (_gate)
        {
            if (_state != NodeState.Running) return [];
            if (!NeedsSessionClock(null)) return _sessions.Values.Where(static p => p.IsActive).ToArray();
        }
        var now = Clock.GetUtcNow();
        lock (_gate) return _state == NodeState.Running ? _sessions.Values.Where(p => p.IsActiveAt(now)).ToArray() : [];
    }

    internal void Detach(PeerSession session)
    {
        lock (_gate) _sessions.Remove(session.SessionId);
    }

    /// <summary>Closes admission and drains work using the first caller's grace period.</summary>
    public Task StopAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gracePeriod, TimeSpan.Zero);
        lock (_gate) return BeginStop(gracePeriod).WaitAsync(cancellationToken);
    }

    // A hosting deadline bounds the node's grace period. Public StopAsync
    // cancellation still affects only the caller observing the shared stop.
    internal Task StopHostedAsync(CancellationToken deadline)
    {
        lock (_gate) return BeginStop(Limits.CallTimeout, deadline);
    }

    private Task BeginStop(TimeSpan grace, CancellationToken hostDeadline = default)
    {
        if (_stop != null) return _stop;
        SealRetirements();
        if (_state != NodeState.Faulted) _state = NodeState.Draining;
        foreach (var target in _targets.Values)
            target.Removed = RecordChange(target.RegistrationId, ++target.Version, target.Current.Retire());
        _targets.Clear();
        SignalConnectionChanges();
        SignalCapacity();
        _retirements.Add(_inbound.Retire().WhenReleased);
        _retirements.Add(_outbound.Retire().WhenReleased);
        if (_preparing == 0) _prepared.TrySetResult();
        foreach (var owner in _directory.Values.Distinct().ToArray()) Remove(owner, null, default);
        return _stop = Task.Run(() => StopCoreAsync(grace, hostDeadline));
    }

    private async Task StopCoreAsync(TimeSpan grace, CancellationToken hostDeadline)
    {
        // Charge shutdown setup to the original grace period. If the clock
        // fails, still register physical cleanup before interrupting the work.
        RpcDeadline deadline = default;
        Exception? deadlineError = null;
        try { deadline = RpcDeadline.Create(grace, Clock); }
        catch (Exception error) { deadlineError = error; }
        PeerSession[] sessions;
        Task[] workers;
        Task[] retirements;
        DrainCounter[] retiring;
        lock (_gate)
        {
            retiring = [.. _retiringCalls];
            _retiringCalls.Clear();
            sessions = [.. _sessions.Values];
            workers = [.. _workers, .. _connecting.Values];
            retirements = [.. _retirements];
        }
        var stopWork = Task.WhenAll(sessions.Select(peer => peer.DrainAsync()).Concat(retirements)
            .Append(Task.Run(() => CloseTransportsAsync(workers))));
        // Dispose still owns the physical tail even when the observer's grace
        // expires during an uncooperative listener or credential callback.
        lock (_gate)
        {
            // Count the snapshot only through stopWork. Any cleanup registered
            // since the snapshot still belongs to disposal.
            _retirements.ExceptWith(retirements);
            _retirements.Add(stopWork);
        }
        try
        {
            if (deadlineError != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(deadlineError);
            // Race the deadline against a completion signal. A late cleanup
            // failure cannot change the outcome of the observation.
            var observation = Task.WhenAny(stopWork).WaitAsync(deadline.GetRemaining(Clock), Clock, hostDeadline);
            try { await observation.ConfigureAwait(false); }
            catch (TimeoutException) { return; }
            catch (OperationCanceledException) when (hostDeadline.IsCancellationRequested) { return; }

            if (stopWork.Exception is { InnerExceptions.Count: > 1 } failures) throw failures;
            await stopWork.ConfigureAwait(false);
        }
        finally
        {
            // Gateway executions have no transport to abort. Signal them and
            // old native calls through the same admission-time cancellation
            // sources, leaving their actual cleanup attached to stopWork.
            foreach (var counter in retiring) counter.RequestCancellation();
            foreach (var session in sessions) session.Abort();
            var interrupt = _interruptInterceptors.CancelAsync();
            lock (_gate)
            {
                if (!interrupt.IsCompletedSuccessfully) _retirements.Add(interrupt);
                if (_state != NodeState.Faulted) _state = NodeState.Stopped;
            }
        }
    }

    private async Task CloseTransportsAsync(Task[] workers)
    {
        var cancelling = _stopping.CancelAsync();
        if (_start != null)
            try { await _start.ConfigureAwait(false); } catch (Exception) when (_stopping.IsCancellationRequested) { }
        var errors = new List<Exception>();
        foreach (var resource in _listeners.Values.Cast<IAsyncDisposable>().Concat(_dialers.Values))
            try { await resource.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { errors.Add(ex); }
        foreach (var worker in workers)
            try { await worker.ConfigureAwait(false); } catch (Exception) when (_stopping.IsCancellationRequested) { }
        await cancelling.ConfigureAwait(false);
        if (errors.Count > 0) throw new AggregateException(errors);
    }

    /// <summary>Releases this owner and waits for outstanding cleanup.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            var stop = BeginStop(TimeSpan.FromSeconds(10));
            return new(_dispose ??= Task.Run(async () =>
            {
                try { await stop.ConfigureAwait(false); }
                finally
                {
                    try
                    {
                        await ProducersDrained.ConfigureAwait(false);
                        Task[] tails;
                        RpcModule[] imports;
                        lock (_gate)
                        {
                            tails = [.. _retirements, .. _sessions.Values.Select(s => s.Completion)];
                            imports = [.. _imports];
                        }
                        var cleanup = Task.WhenAll(tails);
                        try { await cleanup.ConfigureAwait(false); }
                        catch (Exception) when (cleanup.Exception is { InnerExceptions.Count: > 1 } failures) { throw failures; }
                        finally { foreach (var module in imports) DropModule(module); }
                    }
                    finally
                    {
                        _interruptInterceptors.Dispose();
                        _stopping.Dispose();
                        if (_ownsRuntime) RuntimeContext.Dispose();
                        RuntimeContext.ReleaseEndpoint();
                    }
                }
            }));
        }
    }
}
