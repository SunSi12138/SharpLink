using System.Diagnostics;

namespace SharpLink;

internal enum RpcFailureStage : byte
{
    Prepare, Interceptor, Encode, Admission, Queue, Write, AwaitReply, RemoteReply,
    Decode, Upload, Stream, Backoff, Execute
}

// A sampled observer can stop waiting for an interceptor while its physical
// call is still active. Read the submission decision at that boundary.
internal interface IRequestProgress
{
    bool Submitted { get; }
    bool Flushed { get; }
}

// Only a fully sampled activity owns this state. It belongs to one invocation,
// never to the exception, the proxy, or the shared preparation transaction.
internal sealed class RpcFailureTrace
{
    private readonly Lock _gate = new();
    private readonly bool _inbound;
    private RpcFailureStage _stage;
    private int _number;
    private bool _submitted, _known, _priorUnknown;
    private IRequestProgress? _request;
    private string? _source;
    private WeakReference<Exception>? _upload;
    private Snapshot? _lost;
    private WeakReference<Exception>? _preserved, _remote, _nextFailure;
    private bool _expired, _admission;

    internal RpcFailureTrace(bool inbound)
    {
        _inbound = _submitted = _known = inbound;
        _number = inbound ? 1 : 0;
        _stage = inbound ? RpcFailureStage.Admission : RpcFailureStage.Prepare;
    }

    internal void Stage(RpcFailureStage stage, string? source = null)
    {
        lock (_gate)
        {
            if (_expired) return;
            _stage = stage;
            _source = source;
            if (_known) _remote = null;
        }
    }

    internal void StartAttempt(int number)
    {
        lock (_gate)
        {
            _priorUnknown |= _submitted && !_known;
            _submitted = _known = false;
            _stage = RpcFailureStage.Encode;
            _source = null;
            _number = number;
        }
    }

    internal void Queue(IRequestProgress request)
    {
        lock (_gate)
        {
            _stage = RpcFailureStage.Queue;
            _request = request;
        }
    }

    internal void UploadFailed(Exception error)
    {
        // The producer may lose to the reply. Only classify it when the
        // selected terminal still carries that same failure.
        lock (_gate) _upload = new(error);
    }

    internal void Reply(Exception? error, bool admission)
    {
        lock (_gate)
        {
            if (error == null)
            {
                _known = true;
                return;
            }
            // In a OneWay call the incoming rejection may lose to caller
            // cancellation or an upload failure before the receipt is read.
            _remote = new(error);
            _admission = admission;
        }
    }

    internal void FinishAttempt(Exception? failure)
    {
        lock (_gate)
        {
            if (_request != null)
            {
                _submitted = _request.Submitted;
                _stage = CurrentStage(_submitted);
                if (failure is RpcDeliveryException delivery && delivery.Rejects(_request))
                {
                    _known = true;
                    _stage = RpcFailureStage.Admission;
                    _source = "transport";
                    _remote = new(delivery);
                }
                else if (failure != null && Matches(_remote, failure))
                {
                    _known = true;
                    _stage = _admission ? RpcFailureStage.Admission : RpcFailureStage.RemoteReply;
                    _source = "remote";
                }
                else _remote = null;
                _request = null;
            }
            if (_preserved == null && failure is RpcDeliveryException { OutcomeUnknown: true } lost)
                _lost = Capture(lost, attempt: true);
        }
    }

    internal void NextFailed(Exception error)
    {
        lock (_gate) _nextFailure = new(error);
    }

    internal void PreserveLost(RpcDeliveryException lost)
    {
        lock (_gate) _preserved = new(lost);
    }

    private RpcFailureStage CurrentStage(bool submitted) =>
        _stage != RpcFailureStage.Queue || !submitted ? _stage :
        _request?.Flushed == true ? RpcFailureStage.AwaitReply : RpcFailureStage.Write;

    internal Snapshot Capture(Exception error, bool attempt, CancellationToken caller = default,
        bool attemptDeadline = false, bool logicalDeadline = false, bool stopped = false)
    {
        lock (_gate)
        {
            if (!attempt && _lost is { } lost && Matches(_preserved, error)) return lost;
            var submitted = _request?.Submitted ?? _submitted;
            var stage = CurrentStage(submitted);
            var origin = _source;
            var cancelledByCaller = error is OperationCanceledException cancelled && caller.IsCancellationRequested &&
                cancelled.CancellationToken == caller;
            if (!attempt && !stopped && _nextFailure != null && !Matches(_nextFailure, error) && !cancelledByCaller &&
                !(logicalDeadline && error is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded }))
            {
                origin = "application";
                stage = RpcFailureStage.Interceptor;
            }
            else if (_known && _remote != null && !Matches(_remote, error))
            {
                origin = null;
                stage = RpcFailureStage.Interceptor;
            }
            var upload = Matches(_upload, error);
            if (upload) stage = RpcFailureStage.Upload;
            var code = stopped ? SharpLinkErrorCode.Unavailable : attemptDeadline ? SharpLinkErrorCode.DeadlineExceeded : error switch
            {
                SharpLinkException sharp => sharp.Code,
                OperationCanceledException => SharpLinkErrorCode.Cancelled,
                _ => _inbound ? SharpLinkErrorCode.RemoteError : SharpLinkErrorCode.Internal
            };
            var source = stopped ? "framework" : attemptDeadline ? "deadline" : origin ?? error switch
            {
                SharpLinkException { FromPeerResult: true } when !_inbound && stage == RpcFailureStage.Prepare => "remote",
                RpcDeliveryException when !_inbound => "transport",
                _ when cancelledByCaller => "caller",
                _ when upload => "application",
                SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } => "deadline",
                _ when stage is RpcFailureStage.Execute or RpcFailureStage.Upload or RpcFailureStage.Interceptor => "application",
                _ => "framework"
            };
            // A detached attempt can still reach the writer until the
            // withdrawal wins. Its physical receipt may settle much later.
            var pending = _request != null && _request is not IRequestSubmission { Withdrawn: true };
            var unknown = !attempt && _priorUnknown || (submitted || pending) && !_known;
            if (_inbound && source is "deadline" or "caller" or "transport")
                unknown = stage != RpcFailureStage.Admission;
            return new(code, (error as SharpLinkException)?.DetailCode ?? 0, stage, source, _number, submitted, unknown);
        }
    }

    private static bool Matches(WeakReference<Exception>? candidate, Exception error)
        => candidate != null && candidate.TryGetTarget(out var target) && ReferenceEquals(target, error);

    internal void Interrupted(SharpLinkErrorCode code, bool disconnected)
    {
        lock (_gate)
            _source = code switch
            {
                SharpLinkErrorCode.DeadlineExceeded => "deadline",
                SharpLinkErrorCode.Cancelled => disconnected ? "transport" : "caller",
                _ => "framework"
            };
    }

    internal void ExpireInbound()
    {
        lock (_gate)
        {
            _expired = true;
            _source = "deadline";
        }
    }

    internal Snapshot CancelInbound(bool disconnected)
    {
        lock (_gate)
            return new(disconnected ? SharpLinkErrorCode.Unavailable : SharpLinkErrorCode.Cancelled,
                0, _stage, disconnected ? "transport" : "caller", _number, true, _stage != RpcFailureStage.Admission);
    }

    internal readonly record struct Snapshot(SharpLinkErrorCode Code, ushort Detail, RpcFailureStage Stage,
        string Source, int Attempt, bool Submitted, bool OutcomeUnknown)
    {
        internal void Publish(Activity activity)
        {
            activity.AddEvent(new ActivityEvent("rpc.failure", tags: new ActivityTagsCollection
            {
                { "code", (int)Code },
                { "detail_code", (int)Detail },
                { "stage", Stage.ToString() },
                { "source", Source },
                { "attempt", Attempt },
                { "submitted", Submitted },
                { "outcome_unknown", OutcomeUnknown }
            }));
        }
    }
}
