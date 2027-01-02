using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace SharpLink;

/// <summary>Diagnostics for the symmetric node. Dimensions never contain peer or application identifiers.</summary>
public static class NodeTelemetry
{
    /// <summary>Activity source shared by incoming, outgoing and physical attempt activities.</summary>
    public static ActivitySource ActivitySource { get; } = new("SharpLink");

    private static readonly Meter Meter = SharpLinkTelemetry.Meter;
    private static readonly Counter<long> Calls = Meter.CreateCounter<long>("rpc.calls");
    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("rpc.attempts");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("rpc.duration", "s");
    private static readonly Histogram<double> QueueTime = Meter.CreateHistogram<double>("rpc.queue.duration", "s");
    private static readonly UpDownCounter<long> Leases = Meter.CreateUpDownCounter<long>("rpc.active.leases");
    private static readonly Histogram<double> RetireTime = Meter.CreateHistogram<double>("rpc.retirement.duration", "s");
    private static readonly Counter<long> RetireOverdue = Meter.CreateCounter<long>("rpc.retirement.grace_exceeded");

    internal sealed class Scope
    {
        private readonly Activity? _activity;
        private readonly long _started;
        private readonly bool _attempt;
        private readonly string _direction, _kind;
        private string? _role;
        internal RpcFailureTrace? Failure { get; }

        internal Scope(bool inbound, RpcMethodKind kind, PeerTransportRole? role, bool attempt, long started,
            RpcFailureTrace? shared)
        {
            _started = started != 0 ? started : Stopwatch.GetTimestamp();
            _attempt = attempt;
            _direction = inbound ? "inbound" : "outbound";
            _kind = kind switch
            {
                RpcMethodKind.Unary => nameof(RpcMethodKind.Unary),
                RpcMethodKind.OneWay => nameof(RpcMethodKind.OneWay),
                RpcMethodKind.ClientStreaming => nameof(RpcMethodKind.ClientStreaming),
                RpcMethodKind.ServerStreaming => nameof(RpcMethodKind.ServerStreaming),
                RpcMethodKind.DuplexStreaming => nameof(RpcMethodKind.DuplexStreaming),
                _ => "Unknown"
            };
            if (ActivitySource.HasListeners())
            {
                _activity = SharpLinkTelemetryObserverIsolation.StartActivity(ActivitySource, attempt ? "rpc.attempt" : "rpc.call",
                    inbound ? ActivityKind.Server : ActivityKind.Client);
                // DiagnosticSource 11 can format a local W3C parent with zero
                // trace flags if a stop listener reads ParentSpanId first.
                // Cache the actual parent ID before handing the span to RPC code.
                if (_activity is { IdFormat: ActivityIdFormat.W3C, Parent: not null })
                    _ = _activity.ParentId;
                _activity?.SetTag("rpc.direction", _direction);
                _activity?.SetTag("rpc.kind", _kind);
                if (_activity?.IsAllDataRequested == true) Failure = shared ?? new(inbound);
            }
            if (role.HasValue) Select(role.Value);
        }

        internal void Select(PeerTransportRole role)
        {
            _role = role == PeerTransportRole.Dialer ? "dialer" : "listener";
            _activity?.SetTag("transport.role", _role);
        }

        internal Task? CancellationReport { get; private set; }

        // The session reader owns remote cancellation. Capture the terminal
        // immediately but never run observers on that reader or under a lock.
        internal void CancelInbound(bool disconnected)
            => CancellationReport = PublishCancellationAsync(disconnected, Stopwatch.GetTimestamp(), Failure?.CancelInbound(disconnected));

        private async Task PublishCancellationAsync(bool disconnected, long ended, RpcFailureTrace.Snapshot? failure)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            Publish(disconnected ? "unavailable" : "cancelled", ended, false, failure);
        }

        internal void Complete(Exception? error = null, bool abandoned = false, bool submitted = false,
            CancellationToken caller = default, RpcFailureTrace? progress = null,
            DeadlineCancellation? interceptor = null)
        {
            // An attempt observes the budget's token. It can be signalled by
            // the outer timer before the transport's own timer has run.
            var budgetCancelled = _attempt && error is OperationCanceledException cancelled && cancelled.CancellationToken == caller;
            var expired = budgetCancelled && interceptor?.TimedOut == true;
            var stopped = interceptor?.StoppedByOwner == true && (budgetCancelled || !_attempt &&
                error is SharpLinkException { Code: SharpLinkErrorCode.Unavailable, FromPeerResult: false } and not RpcDeliveryException);
            var result = abandoned ? "abandoned" : stopped ? "unavailable" : expired ? "deadline" : Outcome(error);
            Publish(result, _attempt ? 0 : Stopwatch.GetTimestamp(), submitted,
                error == null || Failure == null ? null : (progress ?? Failure).Capture(error, _attempt, caller, expired,
                    !_attempt && interceptor?.TimedOut == true, stopped));
        }

        private static string Outcome(Exception? error) => error switch
        {
            null => "ok",
            OperationCanceledException or SharpLinkException { Code: SharpLinkErrorCode.Cancelled } => "cancelled",
            SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } => "deadline",
            SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted } => "capacity",
            SharpLinkException { Code: SharpLinkErrorCode.Unavailable } => "unavailable",
            _ => "error"
        };

        // Neither the reader's control receipt nor a deferred dispatch should
        // wait for diagnostics. Copy only bounded values, never a session,
        // exception, application clock or ambient execution context.
        internal static void RejectInbound(RpcMethodKind kind, PeerTransportRole role, long started, Exception error,
            RpcFailureStage stage)
        {
            if (!CallsEnabled) return;
            var ended = Stopwatch.GetTimestamp();
            if (started == 0) started = ended;
            var code = error switch
            {
                SharpLinkException sharp => sharp.Code,
                OperationCanceledException => SharpLinkErrorCode.Cancelled,
                _ => SharpLinkErrorCode.RemoteError
            };
            var deadline = code == SharpLinkErrorCode.DeadlineExceeded;
            var failure = new RpcFailureTrace.Snapshot(code, (error as SharpLinkException)?.DetailCode ?? 0, stage,
                deadline ? "deadline" : "framework", 1, true, deadline && stage != RpcFailureStage.Admission);
            ThreadPool.UnsafeQueueUserWorkItem(static report =>
            {
                try
                {
                    var trace = new Scope(true, report.kind, report.role, false, report.started, null);
                    trace.Publish(report.result, report.ended, false, trace.Failure == null ? null : report.failure);
                }
                catch (Exception) { /* Observer failures cannot interrupt the session. */ }
            }, (kind, role, started, ended, result: Outcome(error), failure), preferLocal: false);
        }

        private void Publish(string result, long ended, bool submitted, RpcFailureTrace.Snapshot? failure)
        {
            try
            {
                failure?.Publish(_activity!);
                _activity?.SetTag("rpc.outcome", result);
                _activity?.SetStatus(result is "ok" or "abandoned" ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
                var tags = new TagList
                {
                    { "rpc.direction", _direction },
                    { "rpc.kind", _kind },
                    { "rpc.outcome", result }
                };
                if (_role != null) tags.Add("transport.role", _role);
                if (_attempt)
                {
                    var stage = submitted ? "submitted" : "unsent";
                    _activity?.SetTag("rpc.stage", stage);
                    tags.Add("rpc.stage", stage);
                    Attempts.Add(1, tags);
                }
                else
                {
                    var elapsed = Stopwatch.GetElapsedTime(_started, ended).TotalSeconds;
                    SharpLinkTelemetryObserverIsolation.Add(Calls, 1, tags);
                    SharpLinkTelemetryObserverIsolation.Record(Duration, elapsed, tags);
                }
            }
            catch (Exception) { /* Diagnostics callbacks cannot change call completion. */ }
            finally { SharpLinkTelemetryObserverIsolation.DisposeActivity(_activity); }
        }
    }

    internal static long Routed() => Duration.Enabled ? Stopwatch.GetTimestamp() : 0;

    private static bool CallsEnabled => Calls.Enabled || Duration.Enabled || ActivitySource.HasListeners();

    internal static Scope? Begin(bool inbound, RpcMethodDescriptor method, PeerTransportRole? role = null,
        bool attempt = false, long started = 0, RpcFailureTrace? shared = null)
        => (attempt ? Attempts.Enabled : Calls.Enabled || Duration.Enabled) || ActivitySource.HasListeners()
            ? new(inbound, method.Kind, role, attempt, started, shared) : null;

    // Capture both endpoints on the admission path. The synchronous fast
    // path can run on the sole session reader, so publish only on dispatch.
    internal sealed class AdmissionTiming
    {
        internal readonly long Started = Stopwatch.GetTimestamp();
        private long _ended;

        internal void Stop() => _ended = Stopwatch.GetTimestamp();
        internal void Publish() => FinishQueue(Started, "admission", _ended);
    }

    internal static AdmissionTiming? StartAdmission() => QueueTime.Enabled || Duration.Enabled ? new() : null;

    internal static long Queued() => QueueTime.Enabled ? Stopwatch.GetTimestamp() : 0;

    internal static void FinishQueue(long started, string stage, long ended = 0)
    {
        if (started == 0) return;
        try
        {
            var elapsed = Stopwatch.GetElapsedTime(started, ended == 0 ? Stopwatch.GetTimestamp() : ended);
            QueueTime.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("rpc.stage", stage));
        }
        catch (Exception) { }
    }

    internal static void Lease(long delta)
    {
        if (!Leases.Enabled) return;
        try { Leases.Add(delta); } catch (Exception) { }
    }

    internal static void RetirementOverdue()
    {
        if (!RetireOverdue.Enabled) return;
        try { RetireOverdue.Add(1); } catch (Exception) { }
    }

    internal static void ObserveRetirement(Task release)
    {
        if (!RetireTime.Enabled) return;
        // A retirement can outlive the publishing module. Carry only the
        // timestamp, without the publisher's Activity or other AsyncLocals.
        // A static callback also avoids a closure on the disabled path.
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        _ = release.ContinueWith(static (_, state) =>
        {
            try { RetireTime.Record(Stopwatch.GetElapsedTime((long)state!).TotalSeconds); } catch (Exception) { }
        }, Stopwatch.GetTimestamp(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}
