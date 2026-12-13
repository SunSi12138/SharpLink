using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

internal static partial class AllPushMeterAllocationProbe
{
    // The full gate keeps its existing Record/Measure method and warm-up. These separate
    // helper paths intentionally change dispatch/inlining and are attribution diagnostics,
    // not replacements for a failed full-window raw-zero result.
    internal static void RunDiagnostic(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Meter diagnostics require a Release build.");
#else
        if (!RuntimeFeature.IsDynamicCodeCompiled || Environment.Version.Major != 10 ||
            args.Length != 1 || args[0] is not ("full" or "groups"))
            throw new ArgumentException("Usage: --all-push-meter-diagnostic full|groups (.NET 10 JIT)");

        Console.WriteLine($"[MeterDiagnostic] runtime={Environment.Version} thread={Environment.CurrentManagedThreadId} " +
            $"tiered={Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default"} " +
            $"pgo={Environment.GetEnvironmentVariable("DOTNET_TieredPGO") ?? "default"} " +
            $"complusTiered={Environment.GetEnvironmentVariable("COMPlus_TieredCompilation") ?? "default"}");
        Run(groupedDiagnostics: args[0] == "groups");
#endif
    }

    private static DiagnosticGroup[] CreateGroups() =>
    [
        new("client-success", static () =>
        {
            var scope = SharpLinkTelemetry.StartClientCall(Method, Identity);
            scope.Complete();
        }, [("sharplink.calls.started", 1), ("sharplink.calls.completed", 1), ("sharplink.calls.active", 2), ("sharplink.calls.duration", 1)]),
        new("server-success", static () =>
        {
            var scope = SharpLinkTelemetry.StartServerCall(Method, 1, Identity);
            scope.Complete();
        }, [("sharplink.calls.started", 1), ("sharplink.calls.completed", 1), ("sharplink.calls.active", 2), ("sharplink.calls.duration", 1)]),
        new("client-cancellation", static () =>
        {
            var scope = SharpLinkTelemetry.StartClientCall(Method, Identity);
            scope.Complete(Cancellation);
        }, [("sharplink.calls.started", 1), ("sharplink.calls.failed", 1), ("sharplink.calls.active", 2), ("sharplink.calls.duration", 1)]),
        new("server-resource-exhausted", static () =>
        {
            var scope = SharpLinkTelemetry.StartServerCall(Method, 1, Identity);
            scope.Complete(ResourceFailure);
        }, [("sharplink.calls.started", 1), ("sharplink.calls.failed", 1), ("sharplink.calls.active", 2), ("sharplink.calls.duration", 1), ("sharplink.resource_exhausted", 1)]),
        new("consumer-abandoned-scope", static () =>
        {
            var scope = SharpLinkTelemetry.StartClientCall(Method, Identity);
            scope.CompleteConsumerAbandoned();
        }, [("sharplink.calls.started", 1), ("sharplink.calls.failed", 1), ("sharplink.calls.active", 2), ("sharplink.calls.duration", 1)]),
        new("connections", static () =>
        {
            SharpLinkTelemetry.ConnectionOpened("client");
            SharpLinkTelemetry.ConnectionOpened("server");
            SharpLinkTelemetry.ConnectionClosed("client");
            SharpLinkTelemetry.ConnectionClosed("server");
        }, [("sharplink.connections.active", 4)]),
        new("admitted-connections", static () =>
        {
            SharpLinkTelemetry.AddAdmittedConnections(1);
            SharpLinkTelemetry.AddAdmittedConnections(-1);
        }, [("sharplink.connections.admitted", 2)]),
        new("handshakes", static () =>
        {
            SharpLinkTelemetry.AddActiveHandshakes(1);
            SharpLinkTelemetry.AddActiveHandshakes(-1);
        }, [("sharplink.connections.handshakes.active", 2)]),
        new("connection-rejected", static () =>
        {
            SharpLinkTelemetry.RecordConnectionRejected("capacity");
        }, [("sharplink.connections.rejected", 1)]),
        new("resolver-update", static () =>
        {
            SharpLinkTelemetry.RecordClientResolverUpdate();
        }, [("sharplink.client.resolver.updates", 1)]),
        new("resolver-failure", static () =>
        {
            SharpLinkTelemetry.RecordClientResolverFailure();
        }, [("sharplink.client.resolver.failures", 1)]),
        new("reconnect", static () =>
        {
            SharpLinkTelemetry.ReconnectAttempt();
        }, [("sharplink.connections.reconnects", 1)]),
        new("sent-bytes", static () =>
        {
            SharpLinkTelemetry.RecordSentBytes(32);
        }, [("sharplink.transport.bytes.sent", 1)]),
        new("received-bytes", static () =>
        {
            SharpLinkTelemetry.RecordReceivedBytes(32);
        }, [("sharplink.transport.bytes.received", 1)]),
        new("send-queue", static () =>
        {
            SharpLinkTelemetry.AddSendQueueBytes(32);
            SharpLinkTelemetry.AddSendQueueBytes(-32);
        }, [("sharplink.send.queue.bytes", 2)]),
        new("pending-requests", static () =>
        {
            SharpLinkTelemetry.AddPendingRequests(1);
            SharpLinkTelemetry.AddPendingRequests(-1);
        }, [("sharplink.requests.pending", 2)]),
        new("active-streams", static () =>
        {
            SharpLinkTelemetry.AddActiveStreams(1);
            SharpLinkTelemetry.AddActiveStreams(-1);
        }, [("sharplink.streams.active", 2)]),
        new("protocol-failure", static () =>
        {
            SharpLinkTelemetry.RecordProtocolFailure("server");
        }, [("sharplink.protocol.failures", 1)]),
        new("authentication-failure", static () =>
        {
            SharpLinkTelemetry.RecordAuthenticationFailure("server");
        }, [("sharplink.authentication.failures", 1)]),
        new("abandoned-counter", static () =>
        {
            SharpLinkTelemetry.RecordAbandonedCall("client", "consumer_abandoned");
        }, [("sharplink.calls.abandoned", 1)]),
        new("late-response", static () =>
        {
            SharpLinkTelemetry.RecordLateResponseDropped("client");
        }, [("sharplink.responses.late_dropped", 1)]),
        new("forced-stop", static () =>
        {
            SharpLinkTelemetry.RecordForcedStopCalls(1);
        }, [("sharplink.server.stop.unfinished_calls", 1)]),
        new("shared-memory-connection", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemoryConnection("client", 65536);
            SharpLinkTelemetry.RecordSharedMemoryConnection("server", 65536);
        }, [("sharplink.shared_memory.connections", 2)]),
        new("shared-memory-spill", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemorySpillBytes(32, "capacity");
        }, [("sharplink.shared_memory.spill.bytes", 1)]),
        new("shared-memory-direct", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemoryDirectWriteBytes(32);
        }, [("sharplink.shared_memory.direct_write.bytes", 1)]),
        new("shared-memory-spill-copy", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemorySpillCopyBytes(32);
        }, [("sharplink.shared_memory.spill.copy.bytes", 1)]),
        new("shared-memory-staging", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemoryStagingBytes(32);
        }, [("sharplink.shared_memory.staging.bytes", 1)]),
        new("shared-memory-staging-copy", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemoryStagingCopyBytes(32);
        }, [("sharplink.shared_memory.staging.copy.bytes", 1)]),
        new("shared-memory-wait", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemoryWait("read");
        }, [("sharplink.shared_memory.waits", 1)]),
        new("shared-memory-notification-request", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemoryNotificationRequest("read");
        }, [("sharplink.shared_memory.notification.requests", 1)]),
        new("shared-memory-notification-coalesced", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemoryNotificationCoalesced("read");
        }, [("sharplink.shared_memory.notification.coalesced", 1)]),
        new("shared-memory-notification", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemoryNotification("read");
        }, [("sharplink.shared_memory.notifications", 1)]),
        new("shared-memory-cursor", static () =>
        {
            SharpLinkTelemetry.RecordSharedMemoryCursorRefresh("read");
        }, [("sharplink.shared_memory.cursor.refreshes", 1)]),
        new("admission-permits", static () =>
        {
            SharpLinkTelemetry.AddAdmissionActivePermits(1);
            SharpLinkTelemetry.AddAdmissionActivePermits(-1);
        }, [("sharplink.admission.permits.active", 2)]),
        new("admission-queue", static () =>
        {
            SharpLinkTelemetry.AddAdmissionQueuedCalls(1);
            SharpLinkTelemetry.AddAdmissionQueuedCalls(-1);
        }, [("sharplink.admission.calls.queued", 2)]),
        new("admission-rejected", static () =>
        {
            SharpLinkTelemetry.RecordAdmissionRejected("server", "capacity");
        }, [("sharplink.admission.calls.rejected", 1)]),
        new("admission-duration", static () =>
        {
            SharpLinkTelemetry.RecordAdmissionQueueDuration(Duration);
        }, [("sharplink.admission.queue.duration", 1)]),
        new("admission-oneway", static () =>
        {
            SharpLinkTelemetry.RecordAdmissionOneWayDropped("server", "capacity");
        }, [("sharplink.admission.oneway.dropped", 1)]),
        new("admission-partitions", static () =>
        {
            SharpLinkTelemetry.AddAdmissionActivePartitions(1);
            SharpLinkTelemetry.AddAdmissionActivePartitions(-1);
        }, [("sharplink.admission.partitions.active", 2)]),
        new("attempt", static () =>
        {
            SharpLinkTelemetry.RecordClientAttempt();
        }, [("sharplink.client.attempts", 1)]),
        new("retry", static () =>
        {
            SharpLinkTelemetry.RecordClientRetry();
        }, [("sharplink.client.retries", 1)]),
        new("endpoint-admission", static () =>
        {
            SharpLinkTelemetry.RecordEndpointAdmissionRejected("capacity");
        }, [("sharplink.client.endpoint_admission.rejected", 1)]),
        new("selection-failure", static () =>
        {
            SharpLinkTelemetry.RecordSelectionFailure("unavailable");
        }, [("sharplink.client.selection.failures", 1)]),
        new("breaker-open", static () =>
        {
            SharpLinkTelemetry.RecordBreakerOpen();
        }, [("sharplink.client.breaker.open", 1)]),
        new("multi-cluster", static () =>
        {
            SharpLinkTelemetry.RecordMultiClusterMutation("replace", "success", Duration);
        }, [("sharplink.client.multicluster.mutations", 1), ("sharplink.client.multicluster.mutation.duration", 1)]),
        new("known-status-helper", static () =>
        {
            GC.KeepAlive(SharpLinkTelemetry.GetMetricStatusName(SharpLinkErrorCode.Cancelled));
            GC.KeepAlive(SharpLinkTelemetry.GetMetricStatusName(SharpLinkErrorCode.ResourceExhausted));
        }, []),
        new("enum-getname-control", static () =>
        {
            GC.KeepAlive(Enum.GetName(SharpLinkErrorCode.Cancelled));
            GC.KeepAlive(Enum.GetName(SharpLinkErrorCode.ResourceExhausted));
        }, []),
        new("counter-control", static () =>
        {
            GC.KeepAlive(Identity);
        }, []),
    ];

    private static void RunGroupedDiagnostics(Dictionary<string, Entry> entries)
    {
        const int rounds = 8192;
        var groups = CreateGroups();

        // Each instrument must be assigned to groups with the exact original per-round
        // multiplicity. Additional enum/counter controls emit nothing.
        var combined = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            foreach (var (name, count) in group.Expected)
            {
                Require(entries.TryGetValue(name, out var entry) && !entry.Observable && count > 0,
                    $"invalid diagnostic instrument {name}");
                combined[name] = combined.GetValueOrDefault(name) + count;
            }
        }
        foreach (var pair in entries)
            Require(combined.GetValueOrDefault(pair.Key) == pair.Value.Expected,
                $"diagnostic coverage differs from full workload for {pair.Key}");

        foreach (var group in groups)
        {
            var expected = group.Expected.ToDictionary(pair => pair.Name, pair => pair.Count, StringComparer.Ordinal);
            var instrumentNames = string.Join(",", expected.Keys);
            if (instrumentNames.Length == 0)
                instrumentNames = "none";

            // "first" refers to the first call through this diagnostic group, not a
            // guarantee that shared runtime/enum/cache code is globally cold.
            Sample("first", 0, 1);
            Sample("warmup", 0, rounds);
            for (var i = 0; i < 3; i++)
                Sample("steady", i, rounds);

            // Exactly one recording thread at a time. Thread startup/closure, counter
            // validation and log formatting are outside each measured helper window.
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Sample("fresh-thread-first", 0, 1);
                    Sample("fresh-thread-warm", 0, rounds);
                    Sample("fresh-thread-steady", 0, rounds);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            })
            { IsBackground = true, Name = "SharpLink-Meter-Diagnostic" };
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(30)))
                throw new TimeoutException($"Meter diagnostic thread stuck in {group.Name}");
            if (failure is not null)
                throw new InvalidOperationException($"Meter diagnostic thread failed in {group.Name}", failure);

            void Sample(string phase, int sample, int iterations)
            {
                foreach (var entry in entries.Values)
                    entry.Count = 0;

                var bytes = MeasureGroup(group.Record, iterations);
                foreach (var pair in entries)
                {
                    var count = expected.GetValueOrDefault(pair.Key) * iterations;
                    Require(pair.Value.Count == count,
                        $"diagnostic {group.Name}/{phase}: {pair.Key} expected {count}, observed {pair.Value.Count}");
                }
                Console.WriteLine($"[MeterGroup] helper={group.Name} phase={phase} sample={sample} " +
                    $"thread={Environment.CurrentManagedThreadId} rounds={iterations} bytes={bytes} instruments={instrumentNames}");
            }
        }

        Console.WriteLine($"[MeterDiagnostic] groups={groups.Length} instruments={combined.Count} complete=true " +
            "(diagnostics only; does not qualify the full gate)");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureGroup(Action record, int rounds)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < rounds; i++)
            record();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private sealed record DiagnosticGroup(string Name, Action Record, (string Name, int Count)[] Expected);
}
