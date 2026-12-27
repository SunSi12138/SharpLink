using System.Reflection;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    public RpcProxy<T> CreateProxy<T>(RpcProxyOptions? options = null) where T : IService
    {
        var metadata = ValidatePreparedFactory(options);
        var registration = _assemblyRegistry.ResolvePreparedLocalRegistration(typeof(T));
        var site = new PreparedContractSite<T>(this, registration, metadata, registration.ContractPreparationState.Get(),
            balancePreparedEndpoints: options?.BalancePreparedEndpoints == true,
            autoPrepareNewConnections: options?.AutoPrepareNewConnections == true);
        return new(site.Service, site);
    }

    public RpcLocalContract GetLocalContract<T>() where T : IService
    {
        EnsurePreparedFactoryAvailable();
        return _assemblyRegistry.CapturePreparedLocalContract(typeof(T));
    }

    public RpcLocalContract GetLocalContract(Assembly registeredAssembly, long contractId)
    {
        ArgumentNullException.ThrowIfNull(registeredAssembly);
        EnsurePreparedFactoryAvailable();
        return _assemblyRegistry.CapturePreparedLocalContract(registeredAssembly, contractId);
    }

    public IRpcContractChannel CreateContractChannel(RpcLocalContract local, RpcProxyOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(local);
        var metadata = ValidatePreparedFactory(options);
        var registration = _assemblyRegistry.ResolvePreparedLocalContract(local);
        return new PreparedContractSite(this, registration, metadata, registration.ContractPreparationState.Get(),
            balancePreparedEndpoints: options?.BalancePreparedEndpoints == true,
            autoPrepareNewConnections: options?.AutoPrepareNewConnections == true);
    }

    private SharpLinkMetadata? ValidatePreparedFactory(RpcProxyOptions? options)
    {
        if (options is { AutoPrepareNewConnections: true, BalancePreparedEndpoints: false })
            throw new ArgumentException("AutoPrepareNewConnections requires BalancePreparedEndpoints.", nameof(options));
        var metadata = options?.Metadata;
        if (metadata is { Count: > 0 } && ProtocolV2PayloadCodec.GetMetadataPayloadLength(metadata) > _protocolOptions.MaxMetadataBytes)
            throw new ArgumentOutOfRangeException(nameof(options), "Proxy metadata exceeds the client size limit.");
        EnsurePreparedFactoryAvailable();
        return metadata;
    }

    private void EnsurePreparedFactoryAvailable()
    {
        if (Volatile.Read(ref _stopStarted) != 0 || DialPhase is ClientDialPhase.Faulted)
            throw CreateConnectionClosedException("Client is not accepting new contract sites.");
    }

    // Internal fixtures isolate their cold preparation state but use the same typed receiver.
    internal PreparedContractSite<T> CreatePreparedContractSite<T>(SharpLinkMetadata? metadata = null) where T : IService
    {
        EnsurePreparedFactoryAvailable();
        if (!Volatile.Read(ref _proxies).TryGetValue(typeof(T), out var registration))
            throw new InvalidOperationException($"Proxy for service interface {typeof(T).FullName} is not registered.");
        return new PreparedContractSite<T>(this, registration, metadata, new());
    }

    internal sealed class PreparedBindingSite
    {
        // An interceptor may complete a local call without a prepared route. Remote dispatch may not.
        internal static PreparedBindingSite Unprepared { get; } = new();

        private readonly PreparedRoute? _single;
        private readonly PreparedRoute[]? _cohort;

        private PreparedBindingSite() { }

        internal PreparedBindingSite(PreparedRoute single) => _single = single;
        internal PreparedBindingSite(PreparedRoute[] cohort) => _cohort = cohort;

        internal bool IsBalanced => _cohort is not null;
        internal ContractBindAck Ack => _single?.Ack ?? (_cohort is { Length: > 0 } cohort
            ? cohort[0].Ack : throw Unavailable());

        internal bool TryGetConnection(out ClientConnection connection)
        {
            connection = null!;
            return _single?.TryGetConnection(out connection) == true;
        }

        internal bool TryGetReadyPinnedConnection(out ClientConnection connection)
        {
            connection = null!;
            return _single?.TryGetReadyConnection(out connection) == true;
        }

        internal PreparedRoute? Find(ClientConnection connection) => Find(connection, out _);

        private PreparedRoute? Find(ClientConnection connection, out PreparedContractRoute? route)
        {
            if (_cohort is null)
            {
                route = _single?.ReadReadyRouteOn(connection);
                return route is not null ? _single : null;
            }
            foreach (var member in _cohort)
                if ((route = member.ReadReadyRouteOn(connection)) is not null)
                    return member;
            route = null;
            return null;
        }

        internal PreparedContractRoute RequireRoute(ClientConnection connection)
        {
            // Reuse the route from the readiness check, not a second weak lookup.
            _ = Find(connection, out var route);
            return route ?? throw Unavailable();
        }

        internal bool ContainsReceipt(ClientConnection connection, ContractBindAck receipt)
            => _cohort is null ? _single?.MatchesReceipt(connection, receipt) == true
                : FindCohortReceipt(connection, receipt) >= 0;

        internal PreparedBindingSite? ResumeReceipt(
            ClientConnection connection, ContractBindAck receipt, PreparedRoute replacement)
        {
            if (_cohort is null)
                return _single?.MatchesReceipt(connection, receipt) == true ? new(replacement) : null;

            var index = FindCohortReceipt(connection, receipt);
            if (index < 0)
                return null;
            var cohort = (PreparedRoute[])_cohort.Clone();
            cohort[index] = replacement;
            return new(cohort);
        }

        internal PreparedBindingSite AppendApprovedMember(PreparedRoute route)
            => new([.. _cohort!, route]);

        internal bool ContainsConnection(ClientConnection connection)
        {
            foreach (var member in _cohort!)
                if (member.TryGetConnection(out var original) && ReferenceEquals(original, connection))
                    return true;
            return false;
        }

        internal void CopyCohortReceiptsTo(List<PreparedRoute> destination)
            => destination.AddRange(_cohort!);

        private int FindCohortReceipt(ClientConnection connection, ContractBindAck receipt)
        {
            var cohort = _cohort!;
            for (var i = 0; i < cohort.Length; i++)
                if (cohort[i].MatchesReceipt(connection, receipt))
                    return i;
            return -1;
        }

        internal bool CanSelectFrom(ClientConnection[] connections)
        {
            foreach (var connection in connections)
                if (connection.CanAcceptCalls && Find(connection) is not null)
                    return true;
            return false;
        }

        internal static SharpLinkException Unavailable()
            => new(SharpLinkErrorCode.Unavailable, "The private RPC site needs a current prepared Session.");
    }

    internal sealed class PreparedRoute(ClientConnection connection, PreparedContractRoute route, ContractBindAck ack)
    {
        // A prepared site is not an owner of a retired physical Session.
        private readonly WeakReference<ClientConnection> _connection = new(connection);
        private readonly WeakReference<PreparedContractRoute> _route = new(route);
        internal ContractBindAck Ack { get; } = ack;

        internal bool TryGetConnection(out ClientConnection connection) => _connection.TryGetTarget(out connection!);
        internal bool TryGetReadyConnection(out ClientConnection connection)
            => TryGetConnection(out connection) && ReadOpenRouteOn(connection) is not null;

        // During coordinated resume the old business gate is already closed.
        // Match the exact earlier publication even though it is no longer callable.
        internal bool MatchesReceipt(ClientConnection connection, ContractBindAck receipt)
            => Ack == receipt && _connection.TryGetTarget(out var original) && ReferenceEquals(original, connection);
        internal PreparedContractRoute? ReadReadyRouteOn(ClientConnection connection)
            => _connection.TryGetTarget(out var original) && ReferenceEquals(original, connection)
                ? ReadOpenRouteOn(connection) : null;

        internal bool IsReadyOn(ClientConnection connection) => ReadReadyRouteOn(connection) is not null;

        private PreparedContractRoute? ReadOpenRouteOn(ClientConnection connection)
            => _route.TryGetTarget(out var route) && route.IsOpenOn(connection.Session) ? route : null;

    }

    internal readonly record struct PreparedClientMethodFacts(RpcMethodDescriptor Descriptor, RpcMetricIdentity MetricIdentity);

    internal sealed class ContractPreparationCell
    {
        private ContractPreparation? _state;
        private FrozenDictionary<long, PreparedClientMethodFacts>? _methods;
        internal AutomaticPreparation? Automatic;

        internal ContractPreparation Get() => LazyInitializer.EnsureInitialized(ref _state);

        // Only a not-yet-published replacement cell receives these dormant receipts.
        internal void InheritResumeReceipts(ContractPreparationCell previous)
            => _state = Volatile.Read(ref previous._state)?.CreateDormantResumeLineage();

        internal FrozenDictionary<long, PreparedClientMethodFacts> GetMethods(SharpLinkGeneratedContractDescriptor contract)
            => Volatile.Read(ref _methods) ?? PublishMethods(contract);

        private FrozenDictionary<long, PreparedClientMethodFacts> PublishMethods(SharpLinkGeneratedContractDescriptor contract)
        {
            var methods = new Dictionary<long, PreparedClientMethodFacts>(contract.Methods.Count);
            foreach (var method in contract.Methods)
            {
                if (!methods.TryAdd(method.MethodId, new(method.Invocation, new RpcMetricIdentity(method.Invocation))))
                    throw new NotSupportedException("The private site requires matching generated method facts.");
            }

            var frozen = methods.ToFrozenDictionary();
            return Interlocked.CompareExchange(ref _methods, frozen, null) ?? frozen;
        }
    }

    internal sealed class ContractPreparation
    {
        internal const int MaximumCohortSize = 64;
        internal readonly Lock Gate = new();
        internal PreparedBindingSite? Ready;
        internal PreparedBindingSite? BalancedReady;
        internal PrepareOperation? InFlight;
        private HashSet<ClientConnection>? _coordinating;
        // Old local-generation membership is evidence for negotiation, not a
        // callable site. These snapshots contain only value receipts and weak references.
        private PreparedBindingSite? _priorPinned;
        private List<PreparedRoute>? _priorCohort;

        // Under Gate. An ordinary Prepare remains exclusive, but distinct
        // physical sessions may each resume a member of the published cohort.
        internal bool Coordinating => _coordinating is { Count: > 0 };

        internal bool TryReserveResume(ClientConnection connection, ContractBindAck source,
            bool soleReadyConnection, out bool establishPin)
        {
            establishPin = false;
            if (InFlight is not null)
                return false;
            if (Ready?.ContainsReceipt(connection, source) != true &&
                BalancedReady?.ContainsReceipt(connection, source) != true &&
                _priorPinned?.ContainsReceipt(connection, source) != true &&
                FindPriorCohortReceipt(connection, source) < 0)
            {
                // The application can remove an unavailable local contract and
                // explicitly deploy compatible code before trying again. The sole
                // negotiated source can establish the new cell's first pin, but
                // it cannot take over a published pin or seed a balanced cohort.
                if (!soleReadyConnection || Coordinating || Ready is not null || BalancedReady is not null ||
                    _priorPinned is not null || _priorCohort is { Count: > 0 })
                    return false;
                establishPin = true;
            }
            return (_coordinating ??= []).Add(connection);
        }

        internal void PublishResume(ClientConnection connection, ContractBindAck source, PreparedRoute resumed, bool establishPin)
        {
            var pinned = establishPin ? new PreparedBindingSite(resumed) : Ready?.ResumeReceipt(connection, source, resumed);
            var balanced = BalancedReady?.ResumeReceipt(connection, source, resumed);
            if (Ready is null && _priorPinned?.ContainsReceipt(connection, source) == true)
                pinned = new(resumed);
            var inheritedIndex = FindPriorCohortReceipt(connection, source);
            if (inheritedIndex >= 0)
            {
                balanced ??= BalancedReady?.AppendApprovedMember(resumed) ?? new PreparedBindingSite([resumed]);
                _priorCohort!.RemoveAt(inheritedIndex);
            }
            if (pinned is null && balanced is null)
                throw PreparedBindingSite.Unavailable();
            if (pinned is not null)
            {
                _priorPinned = null;
                Volatile.Write(ref Ready, pinned);
            }
            if (balanced is not null)
                Volatile.Write(ref BalancedReady, balanced);
        }

        internal void ReleaseResume(ClientConnection connection) => _coordinating!.Remove(connection);

        private int FindPriorCohortReceipt(ClientConnection connection, ContractBindAck source)
            => _priorCohort?.FindIndex(route => route.MatchesReceipt(connection, source)) ?? -1;

        internal void PublishPrepared(PreparedBindingSite ready)
        {
            if (ready.IsBalanced)
            {
                _priorCohort = null;
                Volatile.Write(ref BalancedReady, ready);
            }
            else
            {
                _priorPinned = null;
                Volatile.Write(ref Ready, ready);
            }
        }

        internal ContractPreparation? CreateDormantResumeLineage()
        {
            lock (Gate)
            {
                var pinned = Ready ?? _priorPinned;
                List<PreparedRoute>? cohort = null;
                if (BalancedReady is not null || _priorCohort is { Count: > 0 })
                {
                    cohort = _priorCohort is null ? [] : new(_priorCohort);
                    BalancedReady?.CopyCohortReceiptsTo(cohort);
                }
                return pinned is null && cohort is null ? null
                    : new() { _priorPinned = pinned, _priorCohort = cohort };
            }
        }
    }

    internal sealed class PrepareOperation(ClientConnection? connection, ObservedVersionTarget? observation,
        ClientConnection[]? cohort, object? manifest)
    {
        internal ClientConnection? FixedConnection { get; } = connection;
        internal ObservedVersionTarget? Observation { get; } = observation;
        internal ClientConnection[]? Cohort { get; } = cohort;
        internal bool MatchesSnapshot(ClientConnection[] peers, object snapshot) =>
            ReferenceEquals(manifest, snapshot) && Cohort is { } members && members.Length == peers.Length &&
            Array.TrueForAll(peers, peer => Array.IndexOf(members, peer) >= 0);
        internal TaskCompletionSource<PreparedBindingSite> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal partial class PreparedContractSite : IRpcContractChannel
    {
        private readonly SharpLinkClient _client;
        private readonly ClientProxyRegistration _registration;
        private readonly RpcHash128 _hash;
        private readonly SharpLinkMetadata? _metadata;
        private readonly ContractPreparation _preparation;
        private readonly bool _balancePreparedEndpoints;
        private readonly bool _autoPrepareNewConnections;
        private readonly FrozenDictionary<long, PreparedClientMethodFacts> _methods;
        private readonly StaticOneWayPath _plainOneWayPath;

        internal PreparedContractSite(SharpLinkClient client, ClientProxyRegistration registration,
            SharpLinkMetadata? metadata, ContractPreparation preparation, bool balancePreparedEndpoints = false,
            bool autoPrepareNewConnections = false)
        {
            _client = client;
            _registration = registration;
            _hash = registration.AssemblyFingerprint;
            _metadata = metadata;
            _preparation = preparation;
            _balancePreparedEndpoints = balancePreparedEndpoints;
            _autoPrepareNewConnections = autoPrepareNewConnections;
            _methods = registration.ContractPreparationState.GetMethods(registration.Descriptor);
            _plainOneWayPath = this is IGeneratedProxySite ? StaticOneWayPath.GeneratedPlain : StaticOneWayPath.None;
        }

        public IRpcRuntimeContext RuntimeContext => _client.RuntimeContext;
        internal IRpcCodec<TValue> GetCodec<TValue>() => _registration.Codecs.GetCodec<TValue>();
        internal Func<ContractBindAck, CancellationToken, ValueTask>? BeforePublishingPreparationForTests { get; set; }

        internal ValueTask<ContractBindAck> PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken)
            => PrepareAsync(timeout, cancellationToken, null);

        async ValueTask IRpcContractChannel.PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            _ = await PrepareAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (_autoPrepareNewConnections)
                _client.EnableAutomaticPreparation(_registration);
        }

        internal ValueTask<ContractBindAck> PrepareExactAsync(ObservedVersionTarget observed, TimeSpan timeout,
            CancellationToken cancellationToken)
            => PrepareAsync(timeout, cancellationToken, observed);

        internal ValueTask<ContractBindAck> PrepareAutomaticAsync(ClientConnection[] cohort, object manifest,
            CancellationToken cancellationToken)
            => PrepareAsync(RpcSession.ContractBindingTimeout, cancellationToken, null, cohort, manifest);

        private ValueTask<ContractBindAck> PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken,
            ObservedVersionTarget? observed, ClientConnection[]? cohort = null, object? automaticManifest = null)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, SharpLinkTimer.MaximumDelay);
            cancellationToken.ThrowIfCancellationRequested();
            var deadline = RpcDeadline.Create(timeout, _client._runtimeContext.TimeProvider);
            EnsureLocalReady();
            if (_balancePreparedEndpoints)
            {
                if (observed is not null)
                    throw new NotSupportedException("An exact observed registration names one physical Session, not a cohort.");
                cohort ??= _client.CaptureReadyPreparationConnections();
                if (cohort.Length == 0)
                    throw PreparedBindingSite.Unavailable();
                if (cohort.Length > ContractPreparation.MaximumCohortSize)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Too many Ready Sessions for one prepared cohort.");
            }
            // Only the shared operation leader consults a cluster endpoint selector. Reusing a
            // live Ready site must not consult it again, even if the ranking policy changes.
            var connection = observed is not null ? _client.RequireSingleVersionConnection() : null;
            if (observed is { } exact && (exact.Contract != _registration.Descriptor.ContractId ||
                exact.Hash != _hash || exact.Target == default || !connection!.Session.HasVersionSessionAuthority(exact.Authority)))
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                    "The observed registration does not belong to this contract and physical Session.");
            if (ReadPrepared() is { } current && CanReuse(current, connection, observed, cohort))
                return ValueTask.FromResult(ConfirmWaiter(current, cohort, deadline, cancellationToken));

            return AwaitPreparationAsync(connection, deadline, cancellationToken, observed, cohort, automaticManifest);
        }

        private async ValueTask<ContractBindAck> AwaitPreparationAsync(ClientConnection? connection, RpcDeadline deadline,
            CancellationToken cancellationToken, ObservedVersionTarget? observed, ClientConnection[]? cohort, object? automaticManifest)
        {
            _client.ReserveContractPrepareWaiter();
            try
            {
                var clock = _client._runtimeContext.TimeProvider;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (deadline.IsExpired(clock))
                        throw CreateDeadlineExceededException();
                    EnsureLocalReady();
                    PrepareOperation operation;
                    var start = false;
                    PreparedBindingSite? alreadyReady = null;
                    lock (_preparation.Gate)
                    {
                        if (ReadPrepared() is { } current && CanReuse(current, connection, observed, cohort))
                        {
                            alreadyReady = current;
                            operation = null!;
                        }
                        else if (_preparation.Coordinating)
                        {
                            throw PreparedBindingSite.Unavailable();
                        }
                        else if (_preparation.InFlight is { } pending)
                        {
                            if (!ReferenceEquals(pending.FixedConnection, connection) || pending.Observation != observed ||
                                (pending.Cohort is null) != (cohort is null))
                                throw PreparedBindingSite.Unavailable();
                            operation = pending;
                        }
                        else
                        {
                            operation = _preparation.InFlight = new PrepareOperation(connection, observed, cohort,
                                cohort is null ? null : Volatile.Read(ref _client._remoteContractManifestSnapshot));
                            start = true;
                        }
                    }
                    if (alreadyReady is not null)
                        return ConfirmWaiter(alreadyReady, cohort, deadline, cancellationToken);

                    if (start)
                        StartPreparation(operation);
                    cancellationToken.ThrowIfCancellationRequested();
                    var remaining = deadline.GetRemaining(clock);
                    if (remaining <= TimeSpan.Zero)
                        throw CreateDeadlineExceededException();
                    PreparedBindingSite prepared;
                    try
                    {
                        prepared = await operation.Completion.Task.WaitAsync(remaining, clock, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException) { throw CreateDeadlineExceededException(); }
                    catch (SharpLinkException error) when (!start && automaticManifest is not null &&
                        error.Code == SharpLinkErrorCode.FailedPrecondition &&
                        !operation.MatchesSnapshot(cohort!, automaticManifest))
                    {
                        // A joined operation may still be rolling back a rejection from an
                        // earlier manifest or a removed peer. Validate our own snapshot
                        // before deferring it indefinitely. Explicit callers keep the error.
                        continue;
                    }
                    // Another caller can capture a larger cohort while this operation is
                    // binding. Join its work, then acquire any missing peers under the
                    // original waiter reservation, cancellation token and deadline.
                    if (cohort is not null && !ReferenceEquals(cohort, operation.Cohort) &&
                        Array.Exists(cohort, peer => Array.IndexOf(operation.Cohort!, peer) < 0))
                    {
                        if (!Array.TrueForAll(cohort, _client.IsPreparationConnectionCurrent))
                            throw PreparedBindingSite.Unavailable();
                        continue;
                    }
                    return ConfirmWaiter(prepared, cohort, deadline, cancellationToken);
                }
            }
            finally { _client.ReturnContractPrepareWaiter(); }
        }

        private PreparedBindingSite? ReadPrepared() => _balancePreparedEndpoints
            ? Volatile.Read(ref _preparation.BalancedReady) : Volatile.Read(ref _preparation.Ready);

        private static bool CanReuse(PreparedBindingSite prepared, ClientConnection? expected,
            ObservedVersionTarget? observed, ClientConnection[]? cohort)
        {
            if (cohort is not null)
            {
                foreach (var peer in cohort)
                    if (!peer.CanAcceptCalls || prepared.Find(peer) is null)
                        return false;
                return true;
            }
            return (observed is not { } exact || prepared.Ack.Authority == exact.Authority && prepared.Ack.Target == exact.Target) &&
                prepared.TryGetConnection(out var connection) && (expected is null || ReferenceEquals(expected, connection)) &&
                connection.CanAcceptCalls && prepared.Find(connection) is not null;
        }

        private ContractBindAck ConfirmWaiter(PreparedBindingSite prepared, ClientConnection[]? cohort, RpcDeadline deadline,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsExpired(_client._runtimeContext.TimeProvider))
                throw CreateDeadlineExceededException();
            EnsureLocalReady();
            if (cohort is not null)
            {
                foreach (var peer in cohort)
                    if (prepared.Find(peer) is null || !_client.IsPreparationConnectionCurrent(peer))
                        throw PreparedBindingSite.Unavailable();
            }
            else if (!prepared.TryGetConnection(out var connection) || prepared.Find(connection) is null ||
                     !_client.IsPreparationConnectionCurrent(connection))
                throw PreparedBindingSite.Unavailable();
            return prepared.Ack;
        }

        private void StartPreparation(PrepareOperation operation)
        {
            // Register before sending so Stop can drain the operation even after all waiters leave.
            bool registered;
            lock (_client._poolGate)
            {
                registered = !_client._poolStopping;
                if (registered)
                    _client.TrackFrameworkTask(operation.Completion.Task, "NStudySitePrepare",
                        TaskObservationMode.ExternallyObserved);
            }
            if (registered)
            {
                _ = RunPreparationAsync(operation);
                return;
            }
            FinishPreparation(operation, null, CreateConnectionClosedException("Client is not accepting Prepare."));
            _ = operation.Completion.Task.Exception;
        }

        private async Task RunPreparationAsync(PrepareOperation operation)
        {
            PreparedBindingSite? ready = null;
            Exception? failure = null;
            CancellationToken timerToken = default;
            try
            {
                // A custom clock may throw even before the first await. Stop owns
                // this operation already and must always see its completion.
                var clock = _client._runtimeContext.TimeProvider;
                var deadline = RpcDeadline.Create(RpcSession.ContractBindingTimeout, clock);
                using var timer = new RpcSession.ContractBindingTimer(clock, _client._logger);
                timerToken = timer.Token;
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(timerToken, _client._shutdownCts.Token);
                var ct = budget.Token;
                EnsureLocalReady();
                if (operation.Cohort is { } cohort)
                {
                    ready = await PrepareCohortAsync(cohort, deadline, ct).ConfigureAwait(false);
                }
                else
                {
                    var connection = operation.FixedConnection ?? _client.SelectPreparationConnection();
                    var route = operation.Observation is null ? FindExistingRoute(connection) : null;
                    route ??= await PreparePhysicalAsync(connection, operation.Observation, deadline, ct).ConfigureAwait(false);
                    ready = new PreparedBindingSite(route);
                }
            }
            catch (OperationCanceledException) when (timerToken.IsCancellationRequested)
            {
                failure = CreateDeadlineExceededException();
            }
            catch (OperationCanceledException) when (_client._shutdownCts.IsCancellationRequested)
            {
                failure = CreateConnectionClosedException("Client is not accepting Prepare.");
            }
            catch (Exception error) { failure = error; }
            finally { FinishPreparation(operation, ready, failure); }
        }

        private PreparedRoute? FindExistingRoute(ClientConnection connection) =>
            Volatile.Read(ref _preparation.Ready)?.Find(connection) ??
            Volatile.Read(ref _preparation.BalancedReady)?.Find(connection);

        private async Task<PreparedBindingSite> PrepareCohortAsync(ClientConnection[] peers, RpcDeadline deadline, CancellationToken ct)
        {
            var routes = new PreparedRoute[peers.Length];
            var installed = new List<(ClientConnection Peer, PreparedRoute Route)>();
            try
            {
                for (var i = 0; i < peers.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var peer = peers[i];
                    var route = FindExistingRoute(peer);
                    if (route is null)
                    {
                        route = await PreparePhysicalAsync(peer, null, deadline, ct).ConfigureAwait(false);
                        installed.Add((peer, route));
                    }
                    routes[i] = route;
                }
                EnsureLocalReady();
                ct.ThrowIfCancellationRequested();
                if (deadline.IsExpired(_client._runtimeContext.TimeProvider))
                    throw CreateDeadlineExceededException();
                for (var i = 0; i < peers.Length; i++)
                    if (!routes[i].IsReadyOn(peers[i]) || !_client.IsPreparationConnectionCurrent(peers[i]))
                        throw PreparedBindingSite.Unavailable();
                return new PreparedBindingSite(routes);
            }
            catch
            {
                // Do not replace the published cohort with a partial one or release a route
                // reused from a previously published pinned/cohort preparation.
                foreach (var (peer, route) in installed)
                    await ReleaseFailedPreparationAsync(peer.Session, route.Ack).ConfigureAwait(false);
                throw;
            }
        }

        private async ValueTask<PreparedRoute> PreparePhysicalAsync(ClientConnection connection,
            ObservedVersionTarget? observation, RpcDeadline deadline, CancellationToken operationToken)
        {
            var contract = _registration.Descriptor.ContractId;
            var session = connection.Session;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(operationToken, session.LifetimeToken);
            var ct = budget.Token;
            var bound = default(ContractBindAck);
            try
            {
                EnsureLocalReady();
                ct.ThrowIfCancellationRequested();
                if (!_client.IsPreparationConnectionCurrent(connection))
                    throw PreparedBindingSite.Unavailable();
                // Exact observations bypass only the broadcast manifest, not the peer's registry gate.
                if (observation is null)
                    _client.ValidateRemoteContractOnConnection(_registration, session);
                var ack = await session.PrepareContractBindingAsync(new ContractBind(contract, _hash,
                    observation?.Target ?? default), ct, localModule: _registration.Module, logger: _client._logger)
                    .ConfigureAwait(false);
                if (ack.Status == ContractBindStatus.Full)
                    throw CreatePreparedBindingCapacityError();
                if (ack.Status != ContractBindStatus.Bound)
                    throw new SharpLinkException(SharpLinkErrorCode.Unavailable, $"Private Bind outcome: {ack.Status}.");
                bound = ack;
                if (BeforePublishingPreparationForTests is { } beforePublish)
                    await beforePublish(bound, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (deadline.IsExpired(_client._runtimeContext.TimeProvider))
                    throw CreateDeadlineExceededException();
                EnsureLocalReady();
                var route = session.CapturePreparedRoute(contract);
                if (route.Token != bound.BindingId || route.Target != bound.Target || route.Hash != _hash ||
                    !route.IsOpenOn(session) || !_client.IsPreparationConnectionCurrent(connection))
                    throw PreparedBindingSite.Unavailable();
                return new PreparedRoute(connection, route, bound);
            }
            catch
            {
                await ReleaseFailedPreparationAsync(session, bound).ConfigureAwait(false);
                throw;
            }
        }

        private async ValueTask ReleaseFailedPreparationAsync(RpcSession session, ContractBindAck bound)
        {
            var contract = _registration.Descriptor.ContractId;
            if (bound.BindingId == 0 || !session.HasPreparedBinding(contract, bound.BindingId))
                return;
            // Once a grant is installed its cleanup belongs to the Session, not to the
            // already-failed caller. Release has its own send deadline.
            try { await session.ReleasePreparedBindingAsync(contract, session.LifetimeToken, bound.BindingId).ConfigureAwait(false); }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException and not StackOverflowException)
            {
                if (session.HasPreparedBinding(contract, bound.BindingId))
                    session.NotifyDisconnected(cleanup);
            }
        }

        private void FinishPreparation(PrepareOperation operation, PreparedBindingSite? ready, Exception? error)
        {
            lock (_preparation.Gate)
            {
                if (ready is not null)
                    _preparation.PublishPrepared(ready);
                _preparation.InFlight = null;
            }
            if (error is not null)
                operation.Completion.TrySetException(error);
            else
                operation.Completion.TrySetResult(ready!);
        }

        private void EnsureLocalReady()
        {
            if (_client._shutdownCts.IsCancellationRequested || _client.DialPhase == ClientDialPhase.Stopped)
                throw CreateConnectionClosedException("Client is not accepting new calls.");
            if (_registration.Module is { State: not SharpLinkDynamicModuleState.Running })
                throw PreparedBindingSite.Unavailable();
        }

        internal ManualUnary BindUnary(long methodId) => new(this, FindMethod(methodId, RpcMethodKind.Unary));

        private PreparedClientMethodFacts FindMethod(long methodId, RpcMethodKind kind)
        {
            if (_methods.TryGetValue(methodId, out var method) && method.Descriptor.Kind == kind)
                return method;
            throw new ArgumentOutOfRangeException(nameof(methodId), $"No such local generated {kind} method.");
        }

        internal sealed class ManualUnary(PreparedContractSite site, PreparedClientMethodFacts method)
        {
            internal ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(in TRequest request,
                IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
                SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
                => site.InvokeUnary(method, request, requestCodec, responseCodec, metadata, cancellationToken);
        }

        private PreparedClientMethodFacts ValidateMethod(RpcMethodDescriptor method)
        {
            if (!_methods.TryGetValue(method.MethodId, out var canonical) || canonical.Descriptor != method)
                throw new ArgumentException("The method does not match the local contract's generated declaration.", nameof(method));
            return canonical;
        }

        ValueTask<TResponse> IRpcContractChannel.InvokeUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method,
            in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
            SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkParentDeadline parentDeadline)
            => InvokeUnary(ValidateMethod(method), request, requestCodec, responseCodec, metadata, cancellationToken, in parentDeadline);

        ValueTask<TResponse> IRpcContractChannel.InvokeChildUnaryAsync<TRequest, TResponse>(RpcMethodDescriptor method,
            in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
            in SharpLinkCallContextValue parent, SharpLinkMetadata? metadata, CancellationToken cancellationToken)
        {
            if (parent.SessionId is null)
                throw new ArgumentException("An injected server call context is required.", nameof(parent));
            return InvokeUnary(ValidateMethod(method), request, requestCodec, responseCodec, metadata, cancellationToken, parent.ParentDeadline);
        }

        private ValueTask<TResponse> InvokeUnary<TRequest, TResponse>(PreparedClientMethodFacts facts,
            in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
            SharpLinkMetadata? metadata, CancellationToken cancellationToken, in SharpLinkParentDeadline parent = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var method = facts.Descriptor;
            var prepared = CaptureSiteForCall(method, RpcMethodKind.Unary);
            return _registration.Module is { } module
                ? SharpLinkModuleRpcChannel.InvokeUnaryWithModule(_client, module, method, request, requestCodec,
                    responseCodec, metadata ?? _metadata, cancellationToken, prepared, in parent, facts.MetricIdentity)
                : _client.InvokeUnary(method, request, requestCodec, responseCodec, metadata ?? _metadata,
                    cancellationToken, prepared, in parent, facts.MetricIdentity);
        }

        private PreparedBindingSite CaptureSiteForCall(RpcMethodDescriptor method, RpcMethodKind kind)
        {
            if (method.ContractId != _registration.Descriptor.ContractId || method.Kind != kind)
                throw new InvalidOperationException("The method does not use this private contract receiver.");
            // Capture once even when no binding exists. A later Prepare affects only new calls.
            return ReadPrepared() ?? PreparedBindingSite.Unprepared;
        }

        ValueTask<TResponse> IRpcContractChannel.InvokeClientStreamingAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
            in TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
            SharpLinkMetadata? metadata, CancellationToken ct, SharpLinkParentDeadline parentDeadline)
            => InvokeClientStream(ValidateMethod(method), request, codec, responseCodec, streams, metadata, ct, parentDeadline);

        private ValueTask<TResponse> InvokeClientStream<TRequest, TResponse, TStreams>(PreparedClientMethodFacts facts,
            in TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
            SharpLinkMetadata? metadata, CancellationToken ct, SharpLinkParentDeadline parentDeadline)
            where TStreams : struct, IRpcClientStreamWriter
        {
            ct.ThrowIfCancellationRequested();
            var method = facts.Descriptor;
            var prepared = CaptureSiteForCall(method, RpcMethodKind.ClientStreaming);
            return _registration.Module is { } module
                ? SharpLinkModuleRpcChannel.InvokeClientStreamingWithModule(_client, module, method, request, codec,
                    responseCodec, streams, metadata ?? _metadata, ct, prepared, facts.MetricIdentity, parent: in parentDeadline)
                : _client.InvokeClientStreaming(method, request, codec, responseCodec, streams, metadata ?? _metadata,
                    ct, prepared, null, facts.MetricIdentity, parent: in parentDeadline);
        }

        IAsyncEnumerable<TResponse> IRpcContractChannel.InvokeServerStreamingAsync<TRequest, TResponse>(RpcMethodDescriptor method,
            in TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse> responseCodec,
            SharpLinkMetadata? metadata, CancellationToken ct, SharpLinkParentDeadline parentDeadline)
            => InvokeServerStream(ValidateMethod(method), request, codec, responseCodec, metadata, ct, parentDeadline);

        private IAsyncEnumerable<TResponse> InvokeServerStream<TRequest, TResponse>(PreparedClientMethodFacts facts,
            in TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse> responseCodec,
            SharpLinkMetadata? metadata, CancellationToken ct, SharpLinkParentDeadline parentDeadline)
        {
            var method = facts.Descriptor;
            var prepared = CaptureSiteForCall(method, RpcMethodKind.ServerStreaming);
            return SharpLinkModuleRpcChannel.InvokeServerStreamingDeferred(_client, _registration.Module, method, request,
                codec, responseCodec, metadata ?? _metadata, ct, prepared, facts.MetricIdentity, parent: in parentDeadline);
        }

        IAsyncEnumerable<TResponse> IRpcContractChannel.InvokeDuplexStreamingAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
            in TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
            SharpLinkMetadata? metadata, CancellationToken ct, SharpLinkParentDeadline parentDeadline)
            => InvokeDuplex(ValidateMethod(method), request, codec, responseCodec, streams, metadata, ct, parentDeadline);

        private IAsyncEnumerable<TResponse> InvokeDuplex<TRequest, TResponse, TStreams>(PreparedClientMethodFacts facts,
            in TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
            SharpLinkMetadata? metadata, CancellationToken ct, SharpLinkParentDeadline parentDeadline)
            where TStreams : struct, IRpcClientStreamWriter
        {
            var method = facts.Descriptor;
            var prepared = CaptureSiteForCall(method, RpcMethodKind.DuplexStreaming);
            return SharpLinkModuleRpcChannel.InvokeDuplexStreamingDeferred(_client, _registration.Module, method, request,
                codec, responseCodec, streams, metadata ?? _metadata, ct, prepared, facts.MetricIdentity, parent: in parentDeadline);
        }
    }
    internal sealed class PreparedContractSite<T> : PreparedContractSite, IGeneratedProxySite where T : IService
    {
        internal PreparedContractSite(SharpLinkClient client, ClientProxyRegistration registration,
            SharpLinkMetadata? metadata, ContractPreparation preparation, bool balancePreparedEndpoints = false,
            bool autoPrepareNewConnections = false)
            : base(client, registration, metadata, preparation, balancePreparedEndpoints, autoPrepareNewConnections)
            => Service = (T)registration.Descriptor.ProxyFactory(this, registration.Codecs);

        internal T Service { get; }
    }
}
