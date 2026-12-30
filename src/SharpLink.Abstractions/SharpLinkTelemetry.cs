using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

/// <summary>Exposes SharpLink OpenTelemetry-compatible activity and metric sources.</summary>
public static class SharpLinkTelemetry
{
    /// <summary>Gets the client activity source named <c>SharpLink.Client</c>.</summary>
    public static ActivitySource ClientActivitySource { get; } = new("SharpLink.Client");
    /// <summary>Gets the server activity source named <c>SharpLink.Server</c>.</summary>
    public static ActivitySource ServerActivitySource { get; } = new("SharpLink.Server");
    /// <summary>Gets the process-wide immutable meter named <c>SharpLink</c>.</summary>
    public static Meter Meter { get; } = new("SharpLink");

    private static long _clientActiveEndpointCount;
    private static long _clientReadyEndpointCount;
    private static long _clientDrainingEndpointCount;
    private static long _clientActiveConnectionCount;
    private static long _clientRetiringConnectionCount;

    private static readonly UpDownCounter<long> ActiveConnections =
        Meter.CreateUpDownCounter<long>("sharplink.connections.active", unit: "{connection}");
    private static readonly UpDownCounter<long> AdmittedConnections =
        Meter.CreateUpDownCounter<long>("sharplink.connections.admitted", unit: "{connection}");
    private static readonly UpDownCounter<long> ActiveHandshakes =
        Meter.CreateUpDownCounter<long>("sharplink.connections.handshakes.active", unit: "{connection}");
    private static readonly Counter<long> RejectedConnections =
        Meter.CreateCounter<long>("sharplink.connections.rejected", unit: "{connection}");
    private static readonly ObservableUpDownCounter<long> ClientActiveEndpoints =
        Meter.CreateObservableUpDownCounter(
            "sharplink.client.endpoints.active",
            static () => Volatile.Read(ref _clientActiveEndpointCount),
            unit: "{endpoint}");
    private static readonly ObservableUpDownCounter<long> ClientReadyEndpoints =
        Meter.CreateObservableUpDownCounter(
            "sharplink.client.endpoints.ready",
            static () => Volatile.Read(ref _clientReadyEndpointCount),
            unit: "{endpoint}");
    private static readonly ObservableUpDownCounter<long> ClientDrainingEndpoints =
        Meter.CreateObservableUpDownCounter(
            "sharplink.client.endpoints.draining",
            static () => Volatile.Read(ref _clientDrainingEndpointCount),
            unit: "{endpoint}");
    private static readonly Counter<long> ClientResolverUpdates =
        Meter.CreateCounter<long>("sharplink.client.resolver.updates", unit: "{update}");
    private static readonly Counter<long> ClientResolverFailures =
        Meter.CreateCounter<long>("sharplink.client.resolver.failures", unit: "{failure}");
    private static readonly ObservableUpDownCounter<long> ClientActiveConnections =
        Meter.CreateObservableUpDownCounter(
            "sharplink.client.connections.active",
            static () => Volatile.Read(ref _clientActiveConnectionCount),
            unit: "{connection}");
    private static readonly ObservableUpDownCounter<long> ClientRetiringConnections =
        Meter.CreateObservableUpDownCounter(
            "sharplink.client.connections.retiring",
            static () => Volatile.Read(ref _clientRetiringConnectionCount),
            unit: "{connection}");
    private static readonly Counter<long> Reconnects =
        Meter.CreateCounter<long>("sharplink.connections.reconnects", unit: "{attempt}");
    private static readonly Counter<long> StartedCalls =
        Meter.CreateCounter<long>("sharplink.calls.started", unit: "{call}");
    private static readonly Counter<long> CompletedCalls =
        Meter.CreateCounter<long>("sharplink.calls.completed", unit: "{call}");
    private static readonly Counter<long> FailedCalls =
        Meter.CreateCounter<long>("sharplink.calls.failed", unit: "{call}");
    private static readonly UpDownCounter<long> ActiveCalls =
        Meter.CreateUpDownCounter<long>("sharplink.calls.active", unit: "{call}");
    private static readonly Histogram<double> RequestDuration =
        Meter.CreateHistogram<double>("sharplink.calls.duration", unit: "ms");
    private static readonly Counter<long> SentBytes =
        Meter.CreateCounter<long>("sharplink.transport.bytes.sent", unit: "By");
    private static readonly Counter<long> ReceivedBytes =
        Meter.CreateCounter<long>("sharplink.transport.bytes.received", unit: "By");
    private static readonly UpDownCounter<long> SendQueueBytes =
        Meter.CreateUpDownCounter<long>("sharplink.send.queue.bytes", unit: "By");
    private static readonly UpDownCounter<long> PendingRequests =
        Meter.CreateUpDownCounter<long>("sharplink.requests.pending", unit: "{request}");
    private static readonly UpDownCounter<long> ActiveStreams =
        Meter.CreateUpDownCounter<long>("sharplink.streams.active", unit: "{stream}");
    private static readonly Counter<long> ProtocolFailures =
        Meter.CreateCounter<long>("sharplink.protocol.failures", unit: "{failure}");
    private static readonly Counter<long> AuthenticationFailures =
        Meter.CreateCounter<long>("sharplink.authentication.failures", unit: "{failure}");
    private static readonly Counter<long> ResourceExhausted =
        Meter.CreateCounter<long>("sharplink.resource_exhausted", unit: "{failure}");
    private static readonly Counter<long> AbandonedCalls =
        Meter.CreateCounter<long>("sharplink.calls.abandoned", unit: "{call}");
    private static readonly Counter<long> LateDroppedResponses =
        Meter.CreateCounter<long>("sharplink.responses.late_dropped", unit: "{response}");
    private static readonly Counter<long> ForcedStopCalls =
        Meter.CreateCounter<long>("sharplink.server.stop.unfinished_calls", unit: "{call}");
    private static readonly Counter<long> SharedMemoryConnections =
        Meter.CreateCounter<long>("sharplink.shared_memory.connections", unit: "{connection}");
    private static readonly Counter<long> SharedMemorySpillBytes =
        Meter.CreateCounter<long>("sharplink.shared_memory.spill.bytes", unit: "By");
    private static readonly Counter<long> SharedMemoryDirectWriteBytes =
        Meter.CreateCounter<long>("sharplink.shared_memory.direct_write.bytes", unit: "By");
    private static readonly Counter<long> SharedMemorySpillCopyBytes =
        Meter.CreateCounter<long>("sharplink.shared_memory.spill.copy.bytes", unit: "By");
    private static readonly Counter<long> SharedMemoryStagingBytes =
        Meter.CreateCounter<long>("sharplink.shared_memory.staging.bytes", unit: "By");
    private static readonly Counter<long> SharedMemoryStagingCopyBytes =
        Meter.CreateCounter<long>("sharplink.shared_memory.staging.copy.bytes", unit: "By");
    private static readonly Counter<long> SharedMemoryWaits =
        Meter.CreateCounter<long>("sharplink.shared_memory.waits", unit: "{wait}");
    private static readonly Counter<long> SharedMemoryNotificationRequests =
        Meter.CreateCounter<long>("sharplink.shared_memory.notification.requests", unit: "{notification}");
    private static readonly Counter<long> SharedMemoryNotificationCoalesced =
        Meter.CreateCounter<long>("sharplink.shared_memory.notification.coalesced", unit: "{notification}");
    private static readonly Counter<long> SharedMemoryNotifications =
        Meter.CreateCounter<long>("sharplink.shared_memory.notifications", unit: "{notification}");
    private static readonly Counter<long> SharedMemoryCursorRefreshes =
        Meter.CreateCounter<long>("sharplink.shared_memory.cursor.refreshes", unit: "{refresh}");
    private static readonly UpDownCounter<long> AdmissionActivePermits =
        Meter.CreateUpDownCounter<long>("sharplink.admission.permits.active", unit: "{permit}");
    private static readonly UpDownCounter<long> AdmissionQueuedCalls =
        Meter.CreateUpDownCounter<long>("sharplink.admission.calls.queued", unit: "{call}");
    private static readonly Counter<long> AdmissionRejectedCalls =
        Meter.CreateCounter<long>("sharplink.admission.calls.rejected", unit: "{call}");
    private static readonly Histogram<double> AdmissionQueueDuration =
        Meter.CreateHistogram<double>("sharplink.admission.queue.duration", unit: "s");
    private static readonly Counter<long> AdmissionOneWayDropped =
        Meter.CreateCounter<long>("sharplink.admission.oneway.dropped", unit: "{call}");
    private static readonly UpDownCounter<long> AdmissionActivePartitions =
        Meter.CreateUpDownCounter<long>("sharplink.admission.partitions.active", unit: "{partition}");
    private static readonly Counter<long> ClientAttempts =
        Meter.CreateCounter<long>("sharplink.client.attempts", unit: "{attempt}");
    private static readonly Counter<long> ClientRetries =
        Meter.CreateCounter<long>("sharplink.client.retries", unit: "{retry}");
    private static readonly Counter<long> EndpointAdmissionRejected =
        Meter.CreateCounter<long>("sharplink.client.endpoint_admission.rejected", unit: "{attempt}");
    private static readonly Counter<long> SelectionFailures =
        Meter.CreateCounter<long>("sharplink.client.selection.failures", unit: "{failure}");
    private static readonly Counter<long> BreakerOpen =
        Meter.CreateCounter<long>("sharplink.client.breaker.open", unit: "{rejection}");
    private static readonly Counter<long> MultiClusterMutations =
        Meter.CreateCounter<long>("sharplink.client.multicluster.mutations", unit: "{mutation}");
    private static readonly Histogram<double> MultiClusterMutationDuration =
        Meter.CreateHistogram<double>("sharplink.client.multicluster.mutation.duration", unit: "ms");

    internal static CallScope StartClientCall(RpcMethodDescriptor method, RpcMetricIdentity? metricIdentity = null,
        PeerTransportRole? transportRole = null)
        => StartCall(ClientActivitySource, ActivityKind.Client, "client", method, requestId: 0, metricIdentity, transportRole);

    /// <summary>Starts telemetry for one physical attempt within a logical client call.</summary>
    /// <remarks>
    /// Attempt activities deliberately do not affect the logical call counters. This lets retry
    /// diagnostics show every network attempt while the normal call metrics remain one-per-call.
    /// </remarks>
    internal static AttemptScope StartClientAttempt(
        RpcMethodDescriptor method, int attempt, RpcMetricIdentity? metricIdentity = null,
        PeerTransportRole? transportRole = null)
    {
        if (!ClientActivitySource.HasListeners())
            return default;

        var activity = SharpLinkTelemetryObserverIsolation.StartActivity(
            ClientActivitySource,
            "sharplink.rpc.attempt",
            ActivityKind.Client);
        if (activity is null)
            return default;
        if (activity.IsAllDataRequested)
        {
            var attemptNumbers = AttemptNumberTags.Values;
            var attemptIndex = unchecked((uint)(attempt - 1));
            SetActivityTags(activity, method, metricIdentity, "client", transportRole, "rpc.sharplink.attempt",
                attemptIndex < (uint)attemptNumbers.Length ? attemptNumbers[attemptIndex] : attempt);
        }
        return new AttemptScope(activity);
    }

    private static class AttemptNumberTags
    {
        // Retry policy validation caps attempts at ten. Keep the fallback for
        // direct callers, without paying for these boxes until full sampling.
        internal static readonly object[] Values = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
    }

    internal static CallScope StartServerCall(RpcMethodDescriptor method, long requestId,
        RpcMetricIdentity? metricIdentity = null, PeerTransportRole? transportRole = null)
        => StartCall(ServerActivitySource, ActivityKind.Server, "server", method, requestId, metricIdentity, transportRole);

    internal static bool ClientCallsEnabled =>
        ClientActivitySource.HasListeners() || CallMetricsEnabled;

    internal static bool ServerCallsEnabled =>
        ServerActivitySource.HasListeners() || CallMetricsEnabled;

    internal static void ConnectionOpened(string side)
    {
        RecordDelta(ActiveConnections, 1, side);
        if (side == "client")
            Interlocked.Increment(ref _clientActiveConnectionCount);
    }

    internal static void ConnectionClosed(string side)
    {
        RecordDelta(ActiveConnections, -1, side);
        if (side == "client")
            Interlocked.Decrement(ref _clientActiveConnectionCount);
    }

    internal static void AddAdmittedConnections(long count) => RecordDelta(AdmittedConnections, count, "server");
    internal static void AddActiveHandshakes(long count) => RecordDelta(ActiveHandshakes, count, "server");

    internal static void RecordConnectionRejected(string reason)
        => SharpLinkTelemetryObserverIsolation.Add(
            RejectedConnections,
            1,
            new KeyValuePair<string, object?>("sharplink.admission.reason", reason));

    internal static void AddClientActiveEndpoints(long count)
    {
        if (count != 0)
            Interlocked.Add(ref _clientActiveEndpointCount, count);
    }

    internal static void AddClientReadyEndpoints(long count)
    {
        if (count != 0)
            Interlocked.Add(ref _clientReadyEndpointCount, count);
    }

    internal static void AddClientDrainingEndpoints(long count)
    {
        if (count != 0)
            Interlocked.Add(ref _clientDrainingEndpointCount, count);
    }

    internal static void RecordClientResolverUpdate()
        => SharpLinkTelemetryObserverIsolation.Add(ClientResolverUpdates, 1);

    internal static void RecordClientResolverFailure()
        => SharpLinkTelemetryObserverIsolation.Add(ClientResolverFailures, 1);

    internal static void AddClientRetiringConnections(long count)
    {
        if (count != 0)
            Interlocked.Add(ref _clientRetiringConnectionCount, count);
    }

    internal static void ReconnectAttempt() => Record(Reconnects, 1, "client");
    internal static void RecordSentBytes(long bytes) => RecordPositive(SentBytes, bytes);
    internal static void RecordReceivedBytes(long bytes) => RecordPositive(ReceivedBytes, bytes);
    internal static void AddSendQueueBytes(long bytes) => RecordDelta(SendQueueBytes, bytes);
    internal static void AddPendingRequests(long count) => RecordDelta(PendingRequests, count, "client");
    internal static void AddActiveStreams(long count) => RecordDelta(ActiveStreams, count);
    internal static void RecordProtocolFailure(string side) => Record(ProtocolFailures, 1, side);
    internal static void RecordAuthenticationFailure(string side) => Record(AuthenticationFailures, 1, side);

    internal static void RecordResourceExhausted(
        string side,
        string reason = SharpLinkResourceExhaustion.Unspecified)
        => SharpLinkTelemetryObserverIsolation.Add(
            ResourceExhausted,
            1,
            new KeyValuePair<string, object?>("rpc.side", side),
            new KeyValuePair<string, object?>("rpc.sharplink.resource_exhaustion_reason", reason));

    internal static void RecordAbandonedCall(string side, string terminationReason)
        => SharpLinkTelemetryObserverIsolation.Add(
            AbandonedCalls,
            1,
            new KeyValuePair<string, object?>("rpc.side", side),
            new KeyValuePair<string, object?>(
                "rpc.sharplink.termination_reason",
                terminationReason));

    internal static void RecordLateResponseDropped(string side)
        => Record(LateDroppedResponses, 1, side);
    internal static void RecordForcedStopCalls(long count) => RecordPositive(ForcedStopCalls, count);
    internal static void AddAdmissionActivePermits(long count)
        => RecordDelta(AdmissionActivePermits, count);
    internal static void AddAdmissionQueuedCalls(long count)
        => RecordDelta(AdmissionQueuedCalls, count);
    internal static void AddAdmissionActivePartitions(long count)
        => RecordDelta(AdmissionActivePartitions, count);

    internal static void RecordAdmissionQueueDuration(TimeSpan duration)
    {
        if (duration >= TimeSpan.Zero)
            SharpLinkTelemetryObserverIsolation.Record(
                AdmissionQueueDuration,
                duration.TotalSeconds);
    }

    internal static void RecordAdmissionRejected(string scope, string reason)
        => SharpLinkTelemetryObserverIsolation.Add(
            AdmissionRejectedCalls,
            1,
            new KeyValuePair<string, object?>("sharplink.admission.scope", scope),
            new KeyValuePair<string, object?>("sharplink.admission.reason", reason));

    internal static void RecordAdmissionOneWayDropped(string scope, string reason)
        => SharpLinkTelemetryObserverIsolation.Add(
            AdmissionOneWayDropped,
            1,
            new KeyValuePair<string, object?>("sharplink.admission.scope", scope),
            new KeyValuePair<string, object?>("sharplink.admission.reason", reason));

    internal static void RecordClientAttempt()
        => SharpLinkTelemetryObserverIsolation.Add(ClientAttempts, 1);

    internal static void RecordClientRetry()
        => SharpLinkTelemetryObserverIsolation.Add(ClientRetries, 1);

    internal static void RecordEndpointAdmissionRejected(string reason)
        => SharpLinkTelemetryObserverIsolation.Add(
            EndpointAdmissionRejected,
            1,
            new KeyValuePair<string, object?>("sharplink.admission.reason", reason));

    internal static void RecordSelectionFailure(string reason)
        => SharpLinkTelemetryObserverIsolation.Add(
            SelectionFailures,
            1,
            new KeyValuePair<string, object?>("sharplink.selection.reason", reason));

    internal static void RecordBreakerOpen()
        => SharpLinkTelemetryObserverIsolation.Add(BreakerOpen, 1);

    internal static void RecordMultiClusterMutation(string operation, string result, TimeSpan duration)
    {
        var tags = new TagList
        {
            { "sharplink.multicluster.operation", operation },
            { "sharplink.multicluster.result", result }
        };
        SharpLinkTelemetryObserverIsolation.Add(MultiClusterMutations, 1, tags);
        if (duration >= TimeSpan.Zero)
        {
            SharpLinkTelemetryObserverIsolation.Record(
                MultiClusterMutationDuration,
                duration.TotalMilliseconds,
                tags);
        }
    }

    internal static void RecordSharedMemoryConnection(string side, int capacity)
    {
        // Do not box or initialize the capacity cache before the listener guard.
        if (!SharedMemoryConnections.Enabled)
            return;

        SharpLinkTelemetryObserverIsolation.Add(
            SharedMemoryConnections,
            1,
            new KeyValuePair<string, object?>("rpc.side", side),
            new KeyValuePair<string, object?>("sharplink.shared_memory.capacity", SharedMemoryCapacityTags.Get(capacity)),
            new KeyValuePair<string, object?>("sharplink.shared_memory.notification_backend", "named-pipe-control"));
    }

    private static class SharedMemoryCapacityTags
    {
        // SharedMemoryTransportOptions validates the 13 powers of two from 64 KiB to
        // 256 MiB. Keep this cache bounded, and preserve the int tag for any other input.
        private const int MinShift = 16;
        private const int MaxShift = 28;
        private static readonly object[] Boxes = CreateBoxes();

        // Do not mark this type beforefieldinit: initialization is listener-driven.
        static SharedMemoryCapacityTags() { }

        internal static object Get(int capacity)
        {
            if (capacity >= (1 << MinShift) && capacity <= (1 << MaxShift) &&
                System.Numerics.BitOperations.IsPow2(capacity))
            {
                return Boxes[System.Numerics.BitOperations.Log2((uint)capacity) - MinShift];
            }

            return capacity;
        }

        private static object[] CreateBoxes()
        {
            var boxes = new object[MaxShift - MinShift + 1];
            for (var i = 0; i < boxes.Length; i++)
                boxes[i] = 1 << (MinShift + i);
            return boxes;
        }
    }

    internal static void RecordSharedMemoryDirectWriteBytes(long bytes)
        => RecordPositive(SharedMemoryDirectWriteBytes, bytes);

    internal static void RecordSharedMemorySpillBytes(long bytes, string reason)
    {
        if (bytes > 0)
        {
            SharpLinkTelemetryObserverIsolation.Add(
                SharedMemorySpillBytes,
                bytes,
                new KeyValuePair<string, object?>("sharplink.shared_memory.spill_reason", reason));
        }
    }

    internal static void RecordSharedMemorySpillCopyBytes(long bytes)
        => RecordPositive(SharedMemorySpillCopyBytes, bytes);
    internal static void RecordSharedMemoryStagingBytes(long bytes)
        => RecordPositive(SharedMemoryStagingBytes, bytes);
    internal static void RecordSharedMemoryStagingCopyBytes(long bytes)
        => RecordPositive(SharedMemoryStagingCopyBytes, bytes);

    internal static void RecordSharedMemoryWait(string kind)
        => SharpLinkTelemetryObserverIsolation.Add(
            SharedMemoryWaits,
            1,
            new KeyValuePair<string, object?>("sharplink.shared_memory.wait_kind", kind));

    internal static void RecordSharedMemoryNotificationRequest(string kind)
        => RecordSharedMemoryNotificationMetric(SharedMemoryNotificationRequests, kind);
    internal static void RecordSharedMemoryNotificationCoalesced(string kind)
        => RecordSharedMemoryNotificationMetric(SharedMemoryNotificationCoalesced, kind);
    internal static void RecordSharedMemoryNotification(string kind)
        => RecordSharedMemoryNotificationMetric(SharedMemoryNotifications, kind);

    internal static void RecordSharedMemoryCursorRefresh(string kind)
        => SharpLinkTelemetryObserverIsolation.Add(
            SharedMemoryCursorRefreshes,
            1,
            new KeyValuePair<string, object?>("sharplink.shared_memory.cursor_kind", kind));

    private static void RecordSharedMemoryNotificationMetric(Counter<long> instrument, string kind)
        => SharpLinkTelemetryObserverIsolation.Add(
            instrument,
            1,
            new KeyValuePair<string, object?>("sharplink.shared_memory.notification_kind", kind));

    private static bool CallMetricsEnabled =>
        StartedCalls.Enabled || CompletedCalls.Enabled || FailedCalls.Enabled ||
        ActiveCalls.Enabled || RequestDuration.Enabled || ResourceExhausted.Enabled || AbandonedCalls.Enabled;

    private static CallScope StartCall(
        ActivitySource source,
        ActivityKind kind,
        string side,
        RpcMethodDescriptor method,
        long requestId,
        RpcMetricIdentity? metricIdentity,
        PeerTransportRole? transportRole)
    {
        if (!source.HasListeners() && !CallMetricsEnabled)
            return default;

        Activity? activity = null;
        if (source.HasListeners())
        {
            activity = SharpLinkTelemetryObserverIsolation.StartActivity(
                source,
                "sharplink.rpc",
                kind);
            if (activity is not null && activity.IsAllDataRequested)
            {
                SetActivityTags(activity, method, metricIdentity, side, transportRole, "rpc.sharplink.request_id",
                    requestId == 0 ? null : requestId);
            }
        }

        return CallScope.Start(side, method, activity, metricIdentity);
    }

    private static void SetActivityTags(Activity activity, RpcMethodDescriptor method,
        RpcMetricIdentity? metricIdentity, string side, PeerTransportRole? transportRole,
        string extraKey, object? extraValue)
    {
        // Appending distinct keys avoids repeatedly searching a new span. Sampling
        // and ActivityStarted callbacks can already have populated any of these keys.
        var append = !activity.EnumerateTagObjects().MoveNext();
        Tag("rpc.system", "sharplink");
        if (transportRole is { } role)
        {
            Tag("rpc.side", side);
            Tag("rpc.sharplink.transport_role", role == PeerTransportRole.Dialer ? "dialer" : "listener");
        }
        Tag("rpc.sharplink.contract_id", metricIdentity?.ContractTag ?? (object)method.ContractId);
        Tag("rpc.sharplink.method_id", metricIdentity?.MethodTag ?? (object)method.MethodId);
        Tag("rpc.sharplink.method_kind", GetActivityMethodKindName(method.Kind));
        if (extraValue is not null)
            Tag(extraKey, extraValue);

        void Tag(string key, object value)
        {
            if (append)
                activity.AddTag(key, value);
            else
                activity.SetTag(key, value);
        }
    }

    // Generated methods use these five names. Keep Enum.ToString's numeric
    // representation for unknown descriptors without boxing the normal values.
    private static string GetActivityMethodKindName(RpcMethodKind kind) => kind switch
    {
        RpcMethodKind.Unary => nameof(RpcMethodKind.Unary),
        RpcMethodKind.OneWay => nameof(RpcMethodKind.OneWay),
        RpcMethodKind.ClientStreaming => nameof(RpcMethodKind.ClientStreaming),
        RpcMethodKind.ServerStreaming => nameof(RpcMethodKind.ServerStreaming),
        RpcMethodKind.DuplexStreaming => nameof(RpcMethodKind.DuplexStreaming),
        _ => kind.ToString()
    };

    private static void Record(Counter<long> instrument, long value, string side)
        => SharpLinkTelemetryObserverIsolation.Add(
            instrument,
            value,
            new KeyValuePair<string, object?>("rpc.side", side));

    private static void RecordPositive(Counter<long> instrument, long value)
    {
        if (value > 0)
            SharpLinkTelemetryObserverIsolation.Add(instrument, value);
    }

    private static void RecordDelta(UpDownCounter<long> instrument, long value)
    {
        if (value != 0)
            SharpLinkTelemetryObserverIsolation.Add(instrument, value);
    }

    private static void RecordDelta(UpDownCounter<long> instrument, long value, string side)
    {
        if (value != 0)
        {
            SharpLinkTelemetryObserverIsolation.Add(
                instrument,
                value,
                new KeyValuePair<string, object?>("rpc.side", side));
        }
    }

    internal static string GetMetricStatusName(SharpLinkErrorCode code)
        => Enum.GetName(code) ?? code.ToString();

    private static void RecordCallMetric(
        Counter<long> instrument,
        long value,
        string side,
        ref CallMetricIds ids,
        SharpLinkErrorCode? status)
    {
        if (!instrument.Enabled)
            return;
        var tags = new TagList
        {
            { "rpc.side", side },
            { "rpc.sharplink.contract_id", ids.ContractTag },
            { "rpc.sharplink.method_id", ids.MethodTag }
        };
        if (status is { } code)
            tags.Add("rpc.sharplink.status", GetMetricStatusName(code));
        SharpLinkTelemetryObserverIsolation.Add(instrument, value, tags);
    }

    private static void RecordCallDelta(
        UpDownCounter<long> instrument,
        long value,
        string side,
        ref CallMetricIds ids)
    {
        if (!instrument.Enabled)
            return;
        SharpLinkTelemetryObserverIsolation.Add(
            instrument,
            value,
            new KeyValuePair<string, object?>("rpc.side", side),
            new KeyValuePair<string, object?>("rpc.sharplink.contract_id", ids.ContractTag),
            new KeyValuePair<string, object?>("rpc.sharplink.method_id", ids.MethodTag));
    }

    // Registered calls reuse boxed IDs even if a listener attaches while the call is pending.
    // Descriptor-only internal callers retain lazy boxing on their first enabled measurement.
    private struct CallMetricIds(RpcMethodDescriptor method, RpcMetricIdentity? metricIdentity)
    {
        private readonly long _contractId = method.ContractId;
        private readonly long _methodId = method.MethodId;
        private object? _contractTag = metricIdentity?.ContractTag;
        private object? _methodTag = metricIdentity?.MethodTag;

        internal object ContractTag => _contractTag ??= _contractId;
        internal object MethodTag => _methodTag ??= _methodId;
    }

    internal struct CallScope
    {
        private readonly string? _side;
        private CallMetricIds _ids;
        private readonly Activity? _activity;
        private long _started;
        private bool _completed;

        internal CallScope(
            string side,
            RpcMethodDescriptor method,
            Activity? activity,
            long started,
            RpcMetricIdentity? metricIdentity = null)
        {
            _side = side;
            _ids = new CallMetricIds(method, metricIdentity);
            _activity = activity;
            _started = started;
            _completed = false;
        }

        internal static CallScope Start(string side, RpcMethodDescriptor method, Activity? activity,
            RpcMetricIdentity? metricIdentity = null)
        {
            var scope = new CallScope(side, method, activity, started: 0, metricIdentity);
            RecordCallMetric(StartedCalls, 1, side, ref scope._ids, status: null);
            RecordCallDelta(ActiveCalls, 1, side, ref scope._ids);
            if (RequestDuration.Enabled)
                scope._started = Stopwatch.GetTimestamp();
            return scope;
        }

        internal readonly bool HasCurrentFullActivity =>
            _activity is { IsAllDataRequested: true } activity && ReferenceEquals(Activity.Current, activity);

        internal readonly bool IsEnabled => _side is not null;
        internal readonly bool HasActivity => _activity is not null;

        internal readonly void SetTag(string key, object? value)
        {
            if (_activity?.IsAllDataRequested == true)
                _activity.SetTag(key, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Complete(Exception? exception = null)
        {
            if (_side is null || _completed)
                return;
            _completed = true;
            CompleteEnabled(_side, exception);
        }

        // Restore the dispatcher's context after metric callbacks, then stop the
        // span in its owning context so a mapper never inherits a stopped Activity.
        internal void CompleteSynchronousServerFailure(Exception failure)
        {
            if (_side is null || _completed)
                return;
            _completed = true;
            RecordFailureInContext(this, _side, failure).GetAwaiter().GetResult();
            SharpLinkTelemetryObserverIsolation.DisposeActivity(_activity);
        }

#pragma warning disable CS1998 // Use the async entry boundary to isolate synchronous listener writes.
        private static async ValueTask RecordFailureInContext(CallScope scope, string side, Exception failure)
            => scope.RecordCompletion(side, failure);
#pragma warning restore CS1998

        // Consumer abandonment is a telemetry terminal reason, not a thrown exception.
        // Retain the previous cancellation status and error.type without allocating an exception.
        internal void CompleteConsumerAbandoned()
        {
            if (_side is null || _completed)
                return;
            _completed = true;
            RecordCallMetric(FailedCalls, 1, _side, ref _ids, SharpLinkErrorCode.Cancelled);
            _activity?.SetStatus(ActivityStatusCode.Error, nameof(SharpLinkErrorCode.Cancelled));
            _activity?.SetTag("error.type", typeof(OperationCanceledException).FullName);
            FinishCompletion(_side, SharpLinkErrorCode.Cancelled);
            SharpLinkTelemetryObserverIsolation.DisposeActivity(_activity);
        }

        // Keep the no-observer and already-completed guards small enough to inline.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void CompleteEnabled(string side, Exception? exception)
        {
            RecordCompletion(side, exception);
            SharpLinkTelemetryObserverIsolation.DisposeActivity(_activity);
        }

        private void RecordCompletion(string side, Exception? exception)
        {
            var status = exception switch
            {
                null => (SharpLinkErrorCode?)null,
                SharpLinkException sharpLinkException => sharpLinkException.Code,
                OperationCanceledException => SharpLinkErrorCode.Cancelled,
                _ => SharpLinkErrorCode.Internal
            };
            if (exception is null)
            {
                RecordCallMetric(CompletedCalls, 1, side, ref _ids, status: null);
                _activity?.SetStatus(ActivityStatusCode.Ok);
            }
            else
            {
                RecordCallMetric(FailedCalls, 1, side, ref _ids, status);
                _activity?.SetStatus(ActivityStatusCode.Error, GetMetricStatusName(status.GetValueOrDefault()));
                _activity?.SetTag("error.type", exception.GetType().FullName);
                if (status == SharpLinkErrorCode.ResourceExhausted)
                {
                    var reason = SharpLinkResourceExhaustion.GetReason(exception);
                    RecordResourceExhausted(side, reason);
                    _activity?.SetTag("rpc.sharplink.resource_exhaustion_reason", reason);
                }
            }
            FinishCompletion(side, status);
        }

        private void FinishCompletion(string side, SharpLinkErrorCode? status)
        {
            RecordCallDelta(ActiveCalls, -1, side, ref _ids);
            if (_started != 0 && RequestDuration.Enabled)
            {
                var tags = new TagList
                {
                    { "rpc.side", side },
                    { "rpc.sharplink.contract_id", _ids.ContractTag },
                    { "rpc.sharplink.method_id", _ids.MethodTag },
                    { "rpc.sharplink.status", status is { } code ? GetMetricStatusName(code) : "Ok" }
                };
                SharpLinkTelemetryObserverIsolation.Record(
                    RequestDuration,
                    Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
                    tags);
            }
        }
    }

    internal struct AttemptScope
    {
        private readonly Activity? _activity;
        private bool _completed;

        internal AttemptScope(Activity activity)
        {
            _activity = activity;
        }

        internal readonly bool HasActivity => _activity is not null;

        internal void Complete(Exception? exception = null)
        {
            // A declined or absent Activity has no terminal status to format.
            if (_completed || _activity is null)
                return;
            _completed = true;
            if (exception is null)
            {
                _activity.SetStatus(ActivityStatusCode.Ok);
            }
            else
            {
                var status = exception switch
                {
                    SharpLinkException sharpLinkException => sharpLinkException.Code,
                    OperationCanceledException => SharpLinkErrorCode.Cancelled,
                    _ => SharpLinkErrorCode.Internal
                };
                SetError(_activity, status, exception.GetType());
            }
            SharpLinkTelemetryObserverIsolation.DisposeActivity(_activity);
        }

        // The validated intermediate response would produce a SharpLinkException.
        // Propagation-only listeners also observe the failure tag and terminal status.
        internal void CompleteWireUnavailable()
        {
            if (_completed || _activity is null)
                return;
            _completed = true;
            SetError(_activity, SharpLinkErrorCode.Unavailable, typeof(SharpLinkException));
            SharpLinkTelemetryObserverIsolation.DisposeActivity(_activity);
        }

        private static void SetError(Activity activity, SharpLinkErrorCode status, Type type)
        {
            activity.SetStatus(ActivityStatusCode.Error, GetMetricStatusName(status));
            activity.SetTag("error.type", type.FullName);
        }
    }
}

// A registered method owns these two numeric tag objects. Never retain the contract Type,
// registration, executor or module here: pending telemetry must not root a collectible ALC.
internal sealed class RpcMetricIdentity(RpcMethodDescriptor method)
{
    internal object ContractTag { get; } = method.ContractId;
    internal object MethodTag { get; } = method.MethodId;
}
