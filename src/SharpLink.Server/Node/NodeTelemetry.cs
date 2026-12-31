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
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly bool _attempt;
        private readonly string _direction, _kind;
        private string? _role;
        private volatile bool _submitted;

        internal Scope(bool inbound, RpcMethodDescriptor method, PeerTransportRole? role, bool attempt)
        {
            _attempt = attempt;
            _direction = inbound ? "inbound" : "outbound";
            _kind = method.Kind.ToString();
            if (ActivitySource.HasListeners())
            {
                _activity = SharpLinkTelemetryObserverIsolation.StartActivity(ActivitySource, attempt ? "rpc.attempt" : "rpc.call",
                    inbound ? ActivityKind.Server : ActivityKind.Client);
                _activity?.SetTag("rpc.direction", _direction);
                _activity?.SetTag("rpc.kind", _kind);
            }
            if (role.HasValue) Select(role.Value);
        }

        internal void Select(PeerTransportRole role)
        {
            _role = role == PeerTransportRole.Dialer ? "dialer" : "listener";
            _activity?.SetTag("transport.role", _role);
        }

        internal void Submitted() => _submitted = true;

        internal void Complete(Exception? error = null, bool abandoned = false)
        {
            var result = abandoned ? "abandoned" : error switch
            {
                null => "ok",
                OperationCanceledException or SharpLinkException { Code: SharpLinkErrorCode.Cancelled } => "cancelled",
                SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } => "deadline",
                SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted } => "capacity",
                SharpLinkException { Code: SharpLinkErrorCode.Unavailable } => "unavailable",
                _ => "error"
            };
            try
            {
                _activity?.SetTag("rpc.outcome", result);
                _activity?.SetStatus(error == null ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
                var tags = new TagList
                {
                    { "rpc.direction", _direction },
                    { "rpc.kind", _kind },
                    { "rpc.outcome", result }
                };
                if (_role != null) tags.Add("transport.role", _role);
                if (_attempt)
                {
                    var stage = _submitted ? "submitted" : "unsent";
                    _activity?.SetTag("rpc.stage", stage);
                    tags.Add("rpc.stage", stage);
                    Attempts.Add(1, tags);
                }
                else
                {
                    Calls.Add(1, tags);
                    Duration.Record(Stopwatch.GetElapsedTime(_started).TotalSeconds, tags);
                }
            }
            catch (Exception) { /* Diagnostics callbacks cannot change call completion. */ }
            finally { SharpLinkTelemetryObserverIsolation.DisposeActivity(_activity); }
        }
    }

    internal static Scope? Begin(bool inbound, RpcMethodDescriptor method, PeerTransportRole? role = null, bool attempt = false)
        => (attempt ? Attempts.Enabled : Calls.Enabled || Duration.Enabled) || ActivitySource.HasListeners()
            ? new(inbound, method, role, attempt) : null;

    internal static long Queued() => QueueTime.Enabled ? Stopwatch.GetTimestamp() : 0;

    internal static void FinishQueue(long started, string stage)
    {
        if (started == 0) return;
        try { QueueTime.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, new KeyValuePair<string, object?>("rpc.stage", stage)); }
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
        var started = Stopwatch.GetTimestamp();
        _ = release.ContinueWith(_ =>
        {
            try { RetireTime.Record(Stopwatch.GetElapsedTime(started).TotalSeconds); } catch (Exception) { }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}
