using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Runtime.CompilerServices;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

// Strict push-Meter emission gate. The census makes a newly added instrument require
// an explicit exercised case; no unobserved or silently disabled instrument can pass.
internal static partial class AllPushMeterAllocationProbe
{
    private static readonly RpcMethodDescriptor Method = new(0x12345678, 0x76543210, RpcMethodKind.Unary,
        HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
    private static readonly RpcMetricIdentity Identity = new(Method);
    private static readonly Exception ResourceFailure = new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "preallocated");
    private static readonly Exception Cancellation = new OperationCanceledException("preallocated");
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(1);

    internal static void Run(List<long>? rawSamples = null, bool groupedDiagnostics = false)
    {
        rawSamples ??= new List<long>(3);
        Require(!SharpLinkTelemetry.ClientCallsEnabled && !SharpLinkTelemetry.ServerCallsEnabled,
            "requires no pre-existing RPC observers");

        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["sharplink.connections.active"] = new(4),
            ["sharplink.connections.admitted"] = new(2),
            ["sharplink.connections.handshakes.active"] = new(2),
            ["sharplink.connections.rejected"] = new(1),
            ["sharplink.client.endpoints.active"] = new(0, observable: true),
            ["sharplink.client.endpoints.ready"] = new(0, observable: true),
            ["sharplink.client.endpoints.draining"] = new(0, observable: true),
            ["sharplink.client.resolver.updates"] = new(1),
            ["sharplink.client.resolver.failures"] = new(1),
            ["sharplink.client.connections.active"] = new(0, observable: true),
            ["sharplink.client.connections.retiring"] = new(0, observable: true),
            ["sharplink.connections.reconnects"] = new(1),
            ["sharplink.calls.started"] = new(5),
            ["sharplink.calls.completed"] = new(2),
            ["sharplink.calls.failed"] = new(3),
            ["sharplink.calls.active"] = new(10),
            ["sharplink.calls.duration"] = new(5, floating: true),
            ["sharplink.transport.bytes.sent"] = new(1),
            ["sharplink.transport.bytes.received"] = new(1),
            ["sharplink.send.queue.bytes"] = new(2),
            ["sharplink.requests.pending"] = new(2),
            ["sharplink.streams.active"] = new(2),
            ["sharplink.protocol.failures"] = new(1),
            ["sharplink.authentication.failures"] = new(1),
            ["sharplink.resource_exhausted"] = new(1),
            ["sharplink.calls.abandoned"] = new(1),
            ["sharplink.responses.late_dropped"] = new(1),
            ["sharplink.server.stop.unfinished_calls"] = new(1),
            ["sharplink.shared_memory.connections"] = new(2),
            ["sharplink.shared_memory.spill.bytes"] = new(1),
            ["sharplink.shared_memory.direct_write.bytes"] = new(1),
            ["sharplink.shared_memory.spill.copy.bytes"] = new(1),
            ["sharplink.shared_memory.staging.bytes"] = new(1),
            ["sharplink.shared_memory.staging.copy.bytes"] = new(1),
            ["sharplink.shared_memory.waits"] = new(1),
            ["sharplink.shared_memory.notification.requests"] = new(1),
            ["sharplink.shared_memory.notification.coalesced"] = new(1),
            ["sharplink.shared_memory.notifications"] = new(1),
            ["sharplink.shared_memory.cursor.refreshes"] = new(1),
            ["sharplink.admission.permits.active"] = new(2),
            ["sharplink.admission.calls.queued"] = new(2),
            ["sharplink.admission.calls.rejected"] = new(1),
            ["sharplink.admission.queue.duration"] = new(1, floating: true),
            ["sharplink.admission.oneway.dropped"] = new(1),
            ["sharplink.admission.partitions.active"] = new(2),
            ["sharplink.client.attempts"] = new(1),
            ["sharplink.client.retries"] = new(1),
            ["sharplink.client.endpoint_admission.rejected"] = new(1),
            ["sharplink.client.selection.failures"] = new(1),
            ["sharplink.client.breaker.open"] = new(1),
            ["sharplink.client.multicluster.mutations"] = new(1),
            ["sharplink.client.multicluster.mutation.duration"] = new(1, floating: true),
        };
        var meter = SharpLinkTelemetry.Meter;
        var publicationErrors = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (!ReferenceEquals(instrument.Meter, meter))
                return;
            if (!entries.TryGetValue(instrument.Name, out var entry))
            {
                publicationErrors.Add($"unexpected instrument {instrument.Name} ({instrument.GetType().FullName})");
                return;
            }

            // ObservableInstrument<T> derives directly from Instrument, not Instrument<T>.
            // Keep both the observable/push kind and numeric type checks explicit.
            var numericTypeMatches = entry.Observable
                ? (entry.Floating ? instrument is ObservableInstrument<double> : instrument is ObservableInstrument<long>)
                : (entry.Floating ? instrument is Instrument<double> : instrument is Instrument<long>);
            if (entry.Published || instrument.Enabled || entry.Observable != instrument.IsObservable || !numericTypeMatches)
            {
                publicationErrors.Add($"{instrument.Name}: type={instrument.GetType().FullName}, " +
                    $"observable={instrument.IsObservable}, enabled={instrument.Enabled}, duplicate={entry.Published}");
                return;
            }

            entry.Published = true;
            owner.EnableMeasurementEvents(instrument, entry);
        };
        listener.SetMeasurementEventCallback<long>(static (_, _, _, state) => ((Entry)state!).Count++);
        listener.SetMeasurementEventCallback<double>(static (_, _, _, state) => ((Entry)state!).Count++);
        listener.Start();
        var missing = entries.Where(pair => !pair.Value.Published).Select(pair => pair.Key);
        Require(publicationErrors.Count == 0 && entries.Values.All(e => e.Published),
            $"exact instrument census and exclusive subscription; errors=[{string.Join("; ", publicationErrors)}]; " +
            $"missing=[{string.Join(", ", missing)}]");
        Require(SharpLinkTelemetry.ClientCallsEnabled && SharpLinkTelemetry.ServerCallsEnabled &&
            !SharpLinkTelemetry.ClientActivitySource.HasListeners() && !SharpLinkTelemetry.ServerActivitySource.HasListeners(),
            "all push instruments on, trace off");

        if (groupedDiagnostics)
        {
            RunGroupedDiagnostics(entries);
            return;
        }

        const int rounds = 8192;
        Record(rounds);
        Verify(rounds, poll: false);
        var pushCount = entries.Values.Count(e => !e.Observable);
        var observableCount = entries.Count - pushCount;

        for (var i = 0; i < 3; i++)
        {
            Reset();
            var bytes = Measure(rounds, inject: false);
            rawSamples.Add(bytes);
            Console.WriteLine($"[AllPushMeter] sample={i} instruments={pushCount} rounds={rounds} bytes={bytes}");
            Verify(rounds, poll: false);
        }

        // Same workload and exact predicate, with a positive control. Count and receipt
        // requirements cannot be bypassed just because the allocation counter is zero.
        Reset();
        const int controlRounds = 128;
        var injected = Measure(controlRounds, inject: true);
        Verify(controlRounds, poll: false);
        Require(injected >= controlRounds * 128L && !IsZero(injected), "injected allocation must fail zero predicate");
        Console.WriteLine($"[AllPushMeter] positiveControlBytes={injected} rejected=true");

        // Observable callbacks are collection-time work, not push emission. Verify
        // the inventory and that each returns a value; no zero-GC polling claim.
        Reset();
        listener.RecordObservableInstruments();
        Verify(0, poll: true);
        // Do not discard any raw window or promote a later zero to a pass.
        var passed = rawSamples.Count == 3 && rawSamples.All(IsZero);
        Console.WriteLine($"[AllPushMeter] {(passed ? "PASS" : "FAIL")} push={pushCount} observable={observableCount} " +
            $"rawBytes=[{string.Join(", ", rawSamples)}] (poll excluded from allocation window)");
        Require(passed, $"all three push windows must be exactly zero; rawBytes=[{string.Join(", ", rawSamples)}]");

        void Reset()
        {
            foreach (var entry in entries.Values)
                entry.Count = 0;
        }

        void Verify(int iterations, bool poll)
        {
            foreach (var pair in entries)
            {
                var expected = poll && pair.Value.Observable ? 1 : pair.Value.Expected * iterations;
                Require(pair.Value.Count == expected, $"{pair.Key}: expected {expected}, observed {pair.Value.Count}");
            }
        }
    }

    private static long Measure(int rounds, bool inject)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        Record(rounds);
        if (inject)
            for (var i = 0; i < rounds; i++)
                GC.KeepAlive(new byte[128]);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static bool IsZero(long bytes) => bytes == 0;

    private static void Record(int rounds)
    {
        for (var i = 0; i < rounds; i++)
            RecordRound();
    }

    // Keep the full census out of the driver loop's on-thread OSR compilation.
    // CoreCLR can allocate GC statics and grow its cast cache while importing
    // the aggregate body, independently of the Meter callbacks it exercises.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RecordRound()
    {
        var client = SharpLinkTelemetry.StartClientCall(Method, Identity);
        client.Complete();
        var server = SharpLinkTelemetry.StartServerCall(Method, 1, Identity);
        server.Complete();
        client = SharpLinkTelemetry.StartClientCall(Method, Identity);
        client.Complete(Cancellation);
        server = SharpLinkTelemetry.StartServerCall(Method, 2, Identity);
        server.Complete(ResourceFailure);
        client = SharpLinkTelemetry.StartClientCall(Method, Identity);
        client.CompleteConsumerAbandoned();

        SharpLinkTelemetry.ConnectionOpened("client");
        SharpLinkTelemetry.ConnectionOpened("server");
        SharpLinkTelemetry.ConnectionClosed("client");
        SharpLinkTelemetry.ConnectionClosed("server");
        SharpLinkTelemetry.AddAdmittedConnections(1);
        SharpLinkTelemetry.AddAdmittedConnections(-1);
        SharpLinkTelemetry.AddActiveHandshakes(1);
        SharpLinkTelemetry.AddActiveHandshakes(-1);
        SharpLinkTelemetry.RecordConnectionRejected("capacity");
        SharpLinkTelemetry.RecordClientResolverUpdate();
        SharpLinkTelemetry.RecordClientResolverFailure();
        SharpLinkTelemetry.ReconnectAttempt();
        SharpLinkTelemetry.RecordSentBytes(32);
        SharpLinkTelemetry.RecordReceivedBytes(32);
        SharpLinkTelemetry.AddSendQueueBytes(32);
        SharpLinkTelemetry.AddSendQueueBytes(-32);
        SharpLinkTelemetry.AddPendingRequests(1);
        SharpLinkTelemetry.AddPendingRequests(-1);
        SharpLinkTelemetry.AddActiveStreams(1);
        SharpLinkTelemetry.AddActiveStreams(-1);
        SharpLinkTelemetry.RecordProtocolFailure("server");
        SharpLinkTelemetry.RecordAuthenticationFailure("server");
        SharpLinkTelemetry.RecordAbandonedCall("client", "consumer_abandoned");
        SharpLinkTelemetry.RecordLateResponseDropped("client");
        SharpLinkTelemetry.RecordForcedStopCalls(1);
        SharpLinkTelemetry.RecordSharedMemoryConnection("client", 65536);
        SharpLinkTelemetry.RecordSharedMemoryConnection("server", 65536);
        SharpLinkTelemetry.RecordSharedMemorySpillBytes(32, "capacity");
        SharpLinkTelemetry.RecordSharedMemoryDirectWriteBytes(32);
        SharpLinkTelemetry.RecordSharedMemorySpillCopyBytes(32);
        SharpLinkTelemetry.RecordSharedMemoryStagingBytes(32);
        SharpLinkTelemetry.RecordSharedMemoryStagingCopyBytes(32);
        SharpLinkTelemetry.RecordSharedMemoryWait("read");
        SharpLinkTelemetry.RecordSharedMemoryNotificationRequest("read");
        SharpLinkTelemetry.RecordSharedMemoryNotificationCoalesced("read");
        SharpLinkTelemetry.RecordSharedMemoryNotification("read");
        SharpLinkTelemetry.RecordSharedMemoryCursorRefresh("read");
        SharpLinkTelemetry.AddAdmissionActivePermits(1);
        SharpLinkTelemetry.AddAdmissionActivePermits(-1);
        SharpLinkTelemetry.AddAdmissionQueuedCalls(1);
        SharpLinkTelemetry.AddAdmissionQueuedCalls(-1);
        SharpLinkTelemetry.RecordAdmissionRejected("server", "capacity");
        SharpLinkTelemetry.RecordAdmissionQueueDuration(Duration);
        SharpLinkTelemetry.RecordAdmissionOneWayDropped("server", "capacity");
        SharpLinkTelemetry.AddAdmissionActivePartitions(1);
        SharpLinkTelemetry.AddAdmissionActivePartitions(-1);
        SharpLinkTelemetry.RecordClientAttempt();
        SharpLinkTelemetry.RecordClientRetry();
        SharpLinkTelemetry.RecordEndpointAdmissionRejected("capacity");
        SharpLinkTelemetry.RecordSelectionFailure("unavailable");
        SharpLinkTelemetry.RecordBreakerOpen();
        SharpLinkTelemetry.RecordMultiClusterMutation("replace", "success", Duration);
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition)
            throw new InvalidOperationException($"All push Meter gate: {detail}");
    }

    private sealed class Entry(int expected, bool observable = false, bool floating = false)
    {
        internal readonly int Expected = expected;
        internal readonly bool Observable = observable;
        internal readonly bool Floating = floating;
        internal bool Published;
        internal int Count;
    }
}
