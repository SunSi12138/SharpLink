using System.Runtime.CompilerServices;
using System.Buffers.Binary;

namespace SharpLink;

/// <summary>A transport failure with the known delivery state of the attempt.</summary>
public sealed class RpcDeliveryException : SharpLinkException
{
    internal RpcDeliveryException(bool unknown, Exception? cause = null)
        : base(SharpLinkErrorCode.Unavailable, unknown ? "The peer may have executed this request." :
            "The peer did not accept this request.", cause) => OutcomeUnknown = unknown;

    // Only a GoAway rejection proves a submitted request did not execute.
    // A user producer can rethrow another call's transport exception.
    private readonly WeakReference<IRequestProgress>? _rejected;
    internal RpcDeliveryException(IRequestProgress rejected) : this(false)
    {
        if (NodeTelemetry.ActivitySource.HasListeners()) _rejected = new(rejected);
    }

    internal bool Rejects(IRequestProgress request)
        => _rejected != null && _rejected.TryGetTarget(out var target) && ReferenceEquals(target, request);

    /// <summary>True when a partial write or missing response prevents determining remote execution.</summary>
    public bool OutcomeUnknown { get; }
}

// The immutable business bytes are serialized once. Only the first attempt
// may use the reserved header, so a retry never mutates an in-flight frame.
internal readonly record struct PeerRequest(byte[] Buffer, bool OwnsPrefix = true, PeerPayload? Tail = null, bool Probe = false,
    InterceptorBudget? Interceptor = null)
{
    internal DeadlineCancellation? Plain { get; init; }
    internal DeadlineCancellation? Budget => Interceptor?.Cancellation ?? Plain;
    internal void CheckCancellation(CancellationToken token)
    {
        Budget?.ObserveCallerCancellation();
        token.ThrowIfCancellationRequested();
    }
    internal const int Prefix = 18;
    // Request-only bit in the little-endian metadata count. Admission
    // still requires the publisher's opt-in and the caller's scope.
    internal const ushort ProbeFlag = 0x8000;
    internal ReadOnlyMemory<byte> Body => Tail?.Bytes ?? Buffer.AsMemory(Prefix);
}

internal readonly record struct RouteSelection(BoundRoutes Binding, RpcTarget? Target, BoundRoutes[] Cohort)
{
    internal PeerSession Session => Binding.Session;
    internal bool CanSubmit => TrySubmit(null);
    internal bool TrySubmit(IRequestSubmission? submission) => !Binding.Retired && Session.IsActive &&
        (Target == null ? submission?.TrySubmit() != false : Target.CanSubmit(Cohort, Session, submission));
}

public sealed partial class PeerSession
{
    private PeerSession[] Snapshot() => IsActive ? [this] : [];
    /// <summary>Creates the default generated proxy without sending a request.</summary>
    public T GetProxy<T>() where T : IService => CreateProxy<T>().Service;
    /// <summary>Creates a generated proxy and a handle for explicit preparation.</summary>
    public RpcProxy<T> CreateProxy<T>(RpcProxyOptions? options = null) where T : IService
        => CreateProxyCore<T>(null, options);

    /// <summary>Creates a proxy whose bindings use the requested generation selection on this session only.</summary>
    public RpcProxy<T> CreateRoutedProxy<T>(RpcGenerationSelection selection, RpcProxyOptions? options = null) where T : IService
    {
        ArgumentNullException.ThrowIfNull(selection);
        return CreateProxyCore<T>(selection, options);
    }

    private RpcProxy<T> CreateProxyCore<T>(RpcGenerationSelection? selection, RpcProxyOptions? options) where T : IService
    {
        if (options is { WaitForReconnect: true } or { BalancePreparedEndpoints: true } or { AutoPrepareNewConnections: true })
            throw new ArgumentException("A fixed session does not accept pool or reconnect options.", nameof(options));
        return PeerChannel.Create<T>(_node, Snapshot, options, selection: selection);
    }

    /// <summary>Creates a channel bound to the supplied schema owner and method signatures.</summary>
    public IRpcContractChannel CreateSchemaChannel(SharpLinkSchemaEntry entry, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods)
        => new PeerChannel(_node, Snapshot, new(entry.ContractId, entry.AssemblyHash, methods.ToArray()), null);

    private void CheckAttemptBudget(ref RpcDeadline deadline, in PeerRequest request, CancellationToken token)
    {
        // Encoding, route selection or a deferred first pull can use up the
        // logical budget. Do not start or report a physical attempt then.
        if (deadline.Source is ForeignParentDeadline parent) parent.Refresh(ref deadline, _node.Clock);
        else if (deadline.IsExpired(_node.Clock)) throw Deadline();
        request.CheckCancellation(token);
    }

    private WireCall OpenCall(RouteSelection routes, RpcMethodDescriptor method, PeerRequest request,
        SharpLinkMetadata? metadata, ref RpcDeadline deadline, CancellationToken token, NodeTelemetry.Scope? observation,
        IOutputLifetime? output = null, int outputWidth = 0)
    {
        if (!routes.Binding.Routes.TryGetValue(method.MethodId, out var route))
            throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "The method is outside the permitted view.");
        var policy = CapturePolicy(false);
        var body = request.Body;
        var encoded = MayCompress(body.Length, policy)
            ? EncodeRequest(body, policy, deadline, token)
            : EncodeBusiness(body, false, policy, token);
        // Preserve any tighter local boundary for the writer and later retries.
        if (deadline.Source is ForeignParentDeadline parent) parent.Refresh(ref deadline, _node.Clock);
        var remaining = deadline.GetRemaining(_node.Clock);
        if (remaining == TimeSpan.Zero) throw Deadline();
        byte[] payload;
        PeerPayload? tail = null;
        if (metadata is not { Count: > 0 })
        {
            if (request.Tail != null && _compression == null)
            {
                payload = new byte[PeerRequest.Prefix];
                tail = request.Tail;
            }
            else if (request.OwnsPrefix && _compression == null) payload = request.Buffer;
            else
            {
                payload = GC.AllocateUninitializedArray<byte>(checked(PeerRequest.Prefix + encoded.Length));
                encoded.Span.CopyTo(payload.AsSpan(PeerRequest.Prefix));
            }
            BinaryPrimitives.WriteUInt64LittleEndian(payload, route);
            // Write every prefix byte before the frame can reach the pipe.
            // The writer refreshes the ticks at submission.
            BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(8), remaining.Ticks);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(16), 0);
        }
        else payload = EncodeWithMetadata(route, remaining, metadata, encoded);
        if (request.Probe) payload[PeerRequest.Prefix - 1] |= (byte)(PeerRequest.ProbeFlag >> 8);
        request.CheckCancellation(token);
        // Reserve physical capacity, but leave the wire identity unassigned
        // until the writer has checked the final route, deadline and cancellation.
        observation?.Failure?.Stage(RpcFailureStage.Admission);
        // Custom timer factories can spend part of the budget before the
        // timer starts. Arm under the same cleanup as any other setup failure.
        var customClock = !ReferenceEquals(_node.Clock, TimeProvider.System);
        var due = customClock ? Timeout.InfiniteTimeSpan : remaining;
        WireCall call = output == null && method.Kind == RpcMethodKind.Unary &&
            !method.HasClientStreams && method.ClientStreamCount == 0
            ? new UnaryCall(this, due, token)
            : new PeerCall(this, _origin, 0, method, due, token, policy, request.Interceptor?.Upload);
        call.LogicalBudget = request.Budget;
        var reserved = Interlocked.Increment(ref _pendingCalls);
        try
        {
            // Publish before rechecking the budget. Either the observer
            // withdraws this attempt or cancellation prevents its enqueue.
            if (output == null) request.Interceptor?.ObserveAttempt(call);
            if (customClock)
            {
                // A reply or cancellation can release the logical pipeline while
                // FinishAsync still waits for a physical receipt. Pin the custom
                // clock before submission, since shutdown can forbid new leases
                // before the continuation runs. Uploads already own a producer.
                call.Cancellation.ArmOutbound(ref deadline, _node.Clock,
                    method.HasClientStreams ? null : _node.HoldProducer());
                if (call.TimedOut) throw Deadline();
            }
            request.CheckCancellation(token);
            EnsureBusinessAllowed(method.ContractId);
            if (!IsActive || routes.Binding.Retired) throw Unavailable();
            if (call.TimedOut) throw Deadline();
            if (reserved > _node.Limits.MaxCalls)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Pending call capacity exhausted.");
            if (call is PeerCall peer)
            {
                if (output != null)
                {
                    // Publish before the final check. Abandonment either sees
                    // this call to withdraw it or has already cancelled token.
                    output.ObserveOutput(peer);
                    request.CheckCancellation(token);
                    peer.PrepareOutput(outputWidth);
                }
                if (method.HasClientStreams) peer.ProducerLease = _node.HoldProducer();
                if (observation?.Failure != null && (method.HasClientStreams || method.Kind == RpcMethodKind.OneWay))
                    peer.ObserveOutbound(observation);
            }
            observation?.Failure?.Queue(call);
            _writer.SendRequest(new(PeerOp.Request, _origin, 0, payload, tail), call.Token, deadline, routes, call, call.Receipt);
            return call;
        }
        catch (Exception failure)
        {
            if (failure is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted or SharpLinkErrorCode.Unavailable })
                request.Budget?.Retry?.Begin(call.Cancellation);
            if (output == null) request.Interceptor?.ForgetAttempt(call);
            Interlocked.Decrement(ref _pendingCalls);
            // OpenCall failed before the caller could use FinishAsync. Keep
            // custom timer disposal from detaching the retry's activity
            // across the backoff await.
            if (ExecutionContext.Capture() is { } context)
                ExecutionContext.Run(context, static state => ((WireCall)state!).Finish(), call);
            else call.Finish();
            throw;
        }
    }

    // This is the single request lane's submission point. The reader uses
    // the same lock when accepting GoAway. Never publish a pending ID that
    // was withdrawn or rejected before taking a transport turn.
    internal bool TrySubmit(RouteSelection selection, IRequestSubmission? submission, ref PeerFrame frame)
    {
        lock (_send)
        {
            if (_sent == long.MaxValue)
            {
                _ = DrainAsync();
                return false;
            }
            if (selection.TrySubmit(submission))
            {
                if (submission is WireCall call)
                {
                    var id = ++_sent;
                    call.AssignId(id);
                    _outgoing[id] = call;
                    frame = frame with { Id = id };
                }
                return true;
            }
        }
        // Only publish cancellation after releasing both the target and
        // session locks. The writer still owns the physical receipt.
        if (submission is WireCall rejected)
        {
            rejected.LogicalBudget?.ObserveCallerCancellation();
            rejected.Cancellation.ObserveCallerCancellation();
        }
        return false;
    }

    private static byte[] EncodeWithMetadata(ulong route, TimeSpan remaining, SharpLinkMetadata metadata,
        ReadOnlyMemory<byte> encoded) => PeerFrame.Encode(w =>
    {
        w.Write(route);
        w.Write(remaining.Ticks);
        PeerFrame.WriteMetadata(w, metadata);
        w.Write(encoded.Span);
    });

    private async Task UploadAsync(PeerCall call, IRpcClientStreamWriter? streams)
    {
        if (streams == null) return;
        try { await streams.WriteAsync(call, call.Id, call.UploadToken).ConfigureAwait(false); }
        catch (Exception error) { call.FailUpload(error); throw; }
    }

    private async Task FinishAsync(WireCall call, Task producer, bool completed)
    {
        var flush = call.RequestFlush;
        // A received and flushed scalar reply has no first credit or
        // producer left to join. Finish still cancels the call token.
        if (call is UnaryCall && completed && flush.IsCompletedSuccessfully)
        {
            ReleaseCall(call);
            return;
        }
        call.Cancel();
        // A consumer can retire a stream before its trailer arrives. Settle
        // its waiter before releasing the result so a concurrent late frame
        // must either lose TrySetResult or transfer its reference here.
        if (call is PeerCall peer)
        {
            if (!peer.Result.Task.IsCompleted) peer.Result.TrySetCanceled(call.Token);
            if (peer.Result.Task.IsCompletedSuccessfully) peer.Result.Task.Result.Dispose();
        }
        // A valid response can arrive while the request flush is still
        // pending. Retain the physical slot until its receipt settles even
        // though the logical result has already been delivered.
        if (!flush.IsCompletedSuccessfully)
        {
            try { await flush.ConfigureAwait(false); }
            catch (Exception) { /* A failed or withdrawn write needs no Cancel. */ }
        }
        // A cancelled request can leave its first credit unobserved
        // before the stream reader starts. Join its physical receipt too.
        if (!completed && call is PeerCall output && output.FirstCredit is { IsCompletedSuccessfully: false } credit)
        {
            try { await credit.ConfigureAwait(false); }
            catch (Exception) { /* The logical call already terminated. */ }
        }
        if (!completed && flush.IsCompletedSuccessfully && !_closed.IsCancellationRequested)
            ControlSend(new(PeerOp.Cancel, _origin, call.Id, []));
        try { await producer.ConfigureAwait(false); }
        catch (Exception) { /* The logical completion already selected its result. */ }
        if (call is PeerCall upload && upload.StopUpload() is { IsCompletedSuccessfully: false } callbacks)
        {
            // All writes and producers are done. Allow GoAway and session
            // cleanup to progress, retaining the producer and target leases
            // until every callback on the upload token has actually returned.
            RemoveWireCall(call);
            try { await callbacks.ConfigureAwait(false); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceError("Upload cancellation callback failed: {0}", error.GetType().Name);
            }
            finally { FinishAttempt(call); }
            return;
        }
        ReleaseCall(call);
    }

    private void ReleaseCall(WireCall call)
    {
        FinishAttempt(call);
        RemoveWireCall(call);
    }

    private void FinishAttempt(WireCall call)
    {
        call.Finish();
        if (call.Target != TargetLease.None) _node.ReturnTargetAttempt(this, call, call.Target == TargetLease.Stream);
    }

    private void RemoveWireCall(WireCall call)
    {
        if (call.Id != 0) _outgoing.TryRemove(call.Id, out _);
        Interlocked.Decrement(ref _pendingCalls);
    }

    private Exception Classify(Exception error, WireCall call, BoundRoutes binding, CancellationToken token)
    {
        if (error is OperationCanceledException cancelled)
        {
            // A reader can resume long after its linked token was cancelled.
            // A fault that claimed the result first survives a later caller
            // cancellation. Caller-first cancellation leaves the result cancelled.
            if (call.Failure is { } failure) error = failure;
            else if (call.TimedOut) error = Deadline();
            else if (token.IsCancellationRequested)
                return cancelled.CancellationToken == token ? cancelled : new OperationCanceledException(token);
            else if (_closed.IsCancellationRequested) error = call.Disconnected(error);
        }
        if (error is SharpLinkException { Code: SharpLinkErrorCode.RouteRetired }) RetireBinding(binding);
        return error;
    }

    private DecodedPayload DecodeReply(ReceivedReply reply, SharpLinkMetadata? metadata, WireCall call,
        RpcFailureTrace? progress)
    {
        var response = reply.Read(metadata?.Observation, progress);
        // A cancellation already pending when this continuation resumes
        // cannot replace the selected reply. Once local expansion starts,
        // let the caller and the same deadline interrupt the provider.
        var input = reply.Input;
        var token = input != null && !call.Cancellation.CancellationPending &&
            call.LogicalBudget is not { CancellationPending: true } ? call.Token : default;
        var decoded = DecodeBusiness(response, token, input);
        if (decoded.Owner != null && token.CanBeCanceled)
        {
            // A newer registration on the caller token can hold up both
            // forwards while the decoder runs. Check the original sources
            // before handing over the expanded buffer.
            try
            {
                call.LogicalBudget?.ObserveCallerCancellation();
                call.Cancellation.ObserveCallerCancellation();
                token.ThrowIfCancellationRequested();
            }
            catch
            {
                decoded.Dispose();
                throw;
            }
        }
        if (reply.Owner == null || decoded.Owner != null) return decoded;
        reply.Owner.Retain();
        return new(decoded.Bytes, reply.Owner);
    }

    private static T Deserialize<T>(RpcMethodDescriptor method, IRpcCodec<T>? codec, DecodedPayload decoded)
    {
        using (decoded)
        {
            if (!method.HasResponsePayload) return default!;
            var result = codec!.Deserialize(new ReadOnlySequence<byte>(decoded.Bytes));
            if (result == null && !method.ResponseNullable)
                throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Unexpected null response.");
            return result!;
        }
    }

    // Route selection, submission and result decoding share a single waiter.
    // The logical request survives retries, while the writer keeps a separate
    // reference for each accepted frame until its physical receipt settles.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<T> InvokeAsync<T>(PeerChannel channel, RpcMethodDescriptor method,
        RpcDeadline deadline, PeerRequest request, IRpcCodec<T>? codec, IRpcClientStreamWriter? streams,
        SharpLinkMetadata? metadata, CancellationToken token, NodeTelemetry.Scope? trace, int maxAttempts = 1)
    {
        using var payload = request.Tail;
        RouteSelection routes = default;
        bool pinned = false, submitted = false;
        RpcDeliveryException? uncertain = null;
        for (int number = 1; ; ++number)
        {
            try
            {
                trace?.Failure?.Stage(RpcFailureStage.Prepare);
                request.Budget?.ObserveCallerCancellation();
                if (!pinned)
                    routes = await channel.ChooseAsync(method.MethodId, ref deadline, token, submitted).ConfigureAwait(false);
            }
            // A rejection during replacement binding says nothing about the
            // submitted attempt. Preserve its delivery outcome unless the
            // caller's own budget terminated the logical call.
            catch (SharpLinkException error) when (uncertain != null)
            {
                // A shared Bind has its own HandshakeTimeout. The assignment
                // above has not completed, so routes still names the prior attempt.
                token.ThrowIfCancellationRequested();
                if (deadline.Source is ForeignParentDeadline binding) deadline = binding.Current(deadline);
                if (!error.FromPeerResult && error.Code == SharpLinkErrorCode.DeadlineExceeded &&
                    deadline.IsExpired(routes.Session._node.Clock)) throw;
                trace?.Failure?.PreserveLost(uncertain);
                throw uncertain;
            }
            var session = routes.Session;
            session.CheckAttemptBudget(ref deadline, request, token);
            trace?.Select(session.TransportRole);
            bool retry = number < maxAttempts, refused = false;
            var attempt = NodeTelemetry.Begin(false, method, session.TransportRole, attempt: true, shared: trace?.Failure);
            var observation = trace?.Failure != null ? trace : attempt;
            var progress = observation?.Failure;
            progress?.StartAttempt(number);
            WireCall? call = null;
            var producer = Task.CompletedTask;
            bool completed = false;
            Exception? failure = null;
            DecodedPayload decoded = default;
            try
            {
                call = session.OpenCall(routes, method, request, metadata, ref deadline, token, observation);
                ReceivedReply reply;
                if (call is UnaryCall unary)
                    reply = await unary.Reply.ConfigureAwait(false);
                else
                {
                    var peer = (PeerCall)call;
                    if (method.Kind == RpcMethodKind.OneWay)
                    {
                        await peer.Result.RequestFlush.WaitAsync(peer.Token).ConfigureAwait(false);
                        progress?.Stage(RpcFailureStage.Upload);
                        producer = session.UploadAsync(peer, streams);
                        await producer.WaitAsync(peer.WaitToken).ConfigureAwait(false);
                        progress?.Stage(RpcFailureStage.Interceptor);
                        completed = true;
                        return default!;
                    }

                    if (method.HasClientStreams)
                    {
                        var flush = peer.Result.RequestFlush;
                        // Do not start the producer after a response closed the upload.
                        if (!flush.IsCompleted && !peer.Result.Task.IsCompleted)
                            await Task.WhenAny(flush, peer.Result.Task).ConfigureAwait(false);
                        if (flush.IsCompletedSuccessfully && !peer.Result.Task.IsCompleted)
                            producer = session.UploadAsync(peer, streams);
                    }
                    reply = await peer.Result.Task.ConfigureAwait(false);
                }
                completed = true;
                progress?.Stage(RpcFailureStage.Decode);
                try
                {
                    // Only the explicit pre-execution marker permits replay.
                    // Even on the last attempt it matters for a prior lost reply.
                    refused = (retry || uncertain != null) && reply.IsAdmissionRefusal;
                    retry = retry && refused;
                    decoded = session.DecodeReply(reply, metadata, call, progress);
                }
                finally { if (call is UnaryCall) reply.Dispose(); }
            }
            catch (Exception error)
            {
                failure = call == null ? error : session.Classify(error, call, routes.Binding, token);
                // Only unsent callbacks can change sessions. A submitted
                // retry keeps its exact grant, including the retirement check.
                if (retry && call?.Submitted == true)
                {
                    submitted = true;
                    if (channel.IsFixed || session.TransportRole == PeerTransportRole.Listener)
                    {
                        pinned = true;
                        if (failure is RpcDeliveryException) retry = false;
                    }
                }
                if (!retry || failure is not SharpLinkException
                    { Code: SharpLinkErrorCode.ResourceExhausted or SharpLinkErrorCode.Unavailable })
                {
                    // A refusal proves only this attempt did not execute. Preserve
                    // the original unknown delivery for the logical caller and
                    // report the replacement's rejection on its own attempt.
                    if (uncertain != null && failure is SharpLinkException rejection &&
                        (refused && rejection.FromPeerResult || !completed &&
                            (rejection.Code == SharpLinkErrorCode.Unavailable || call?.Submitted != true &&
                                rejection.Code is not (SharpLinkErrorCode.Cancelled or SharpLinkErrorCode.DeadlineExceeded))))
                    {
                        progress?.PreserveLost(uncertain);
                        throw uncertain;
                    }
                    if (ReferenceEquals(error, failure)) throw;
                    throw failure;
                }
                request.Budget?.Retry?.Begin(call?.Cancellation);
                if (failure is RpcDeliveryException { OutcomeUnknown: true } lost) uncertain = lost;
            }
            finally
            {
                progress?.FinishAttempt(failure);
                attempt?.Complete(failure, submitted: call?.Submitted == true, caller: token, progress: progress,
                    interceptor: request.Budget);
                if (call != null)
                {
                    request.Interceptor?.ForgetAttempt(call);
                    _ = session.FinishAsync(call, producer, completed);
                }
            }

            // Deserialization runs after attempt cleanup and is never retried.
            if (failure == null)
            {
                var result = Deserialize(method, codec, decoded);
                trace?.Failure?.Stage(RpcFailureStage.Interceptor);
                return result;
            }
            request = request with { OwnsPrefix = false };
            trace?.Failure?.Stage(RpcFailureStage.Backoff);
            var delay = TimeSpan.FromMilliseconds(10 * number);
            // An unsent attempt can fail before it has its own timer. The
            // logical budget also survives observer callbacks and timer disposal.
            CheckRetryBudget(request, ref deadline, session._node.Clock, delay, token);
            await WaitForRetryAsync(delay, deadline, session._node.Clock, request.Budget, token).ConfigureAwait(false);
            CheckRetryBudget(request, ref deadline, session._node.Clock, TimeSpan.Zero, token);
            request.Budget?.Retry?.End();
            if (pinned && !routes.CanSubmit)
            {
                // A reverse retry stays on this grant. Its refusal followed
                // by withdrawal cannot settle a prior submitted attempt.
                request.CheckCancellation(token);
                if (uncertain == null) throw Unavailable();
                trace?.Failure?.PreserveLost(uncertain);
                throw uncertain;
            }
        }
    }

    private static void CheckRetryBudget(in PeerRequest request, ref RpcDeadline deadline, TimeProvider clock,
        TimeSpan delay, CancellationToken token)
    {
        request.CheckCancellation(token);
        using var reading = new RetryDeadline.ClockRead();
        if (deadline.Source is ForeignParentDeadline parent) parent.Refresh(ref deadline, clock, out _);
        var remaining = deadline.GetRemaining(clock);
        request.CheckCancellation(token);
        if (remaining <= delay) throw Deadline();
    }

    // No physical attempt owns a timer during backoff. Arm the absolute
    // cutoff before the delay factory can spend part of the remaining time.
    private static async ValueTask WaitForRetryAsync(TimeSpan delay, RpcDeadline deadline, TimeProvider clock,
        DeadlineCancellation? budget, CancellationToken token)
    {
        using var observer = new DeadlineCancellation(Timeout.InfiniteTimeSpan, clock, token);
        budget?.Retry?.Begin(observer);
        observer.ArmOutbound(ref deadline, clock);
        if (!observer.IsSignalled)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ITimer? timer = null;
            try
            {
                timer = clock.CreateTimer(static state => ((TaskCompletionSource)state!).TrySetResult(),
                    ready, delay, Timeout.InfiniteTimeSpan);
                budget?.ObserveCallerCancellation();
                observer.ObserveCallerCancellation();
                if (!observer.IsSignalled && deadline.Source is ForeignParentDeadline parent &&
                    parent.Refresh(ref deadline, clock)) observer.ArmEarlier(ref deadline, clock);
                if (!observer.IsSignalled && deadline.IsExpired(clock)) observer.SignalDeadline();
                if (!observer.IsSignalled) await ready.Task.WaitAsync(observer.Token).ConfigureAwait(false);
            }
            catch (Exception) when (observer.IsSignalled) { /* The caller or deadline already won. */ }
            finally { DeadlineCancellation.DisposeTimer(timer); }
        }

        // The timer can run during cancellation after its timestamp was
        // sampled. Preserve an earlier caller even when the waiter resumed late.
        if (budget?.Retry != null && budget.CallerCancellation.IsCancellationRequested)
            throw new OperationCanceledException(token);
        if (observer.TimedOut) throw Deadline();
        observer.CallerCancellation.ThrowIfCancellationRequested();
    }

    internal async IAsyncEnumerable<T> StreamAsync<T>(RouteSelection routes, RpcMethodDescriptor method,
        PeerRequest request, SharpLinkMetadata? metadata, IRpcClientStreamWriter? streams, IRpcCodec<T> codec,
        RpcDeadline deadline, IOutputLifetime owner, NodeTelemetry.Scope? logical, [EnumeratorCancellation] CancellationToken token)
    {
        CheckAttemptBudget(ref deadline, request, token);
        var attempt = NodeTelemetry.Begin(false, method, TransportRole, attempt: true, shared: logical?.Failure);
        var observation = logical?.Failure != null ? logical : attempt;
        var progress = observation?.Failure;
        progress?.StartAttempt(1);
        PeerCall call;
        try
        {
            call = (PeerCall)OpenCall(routes, method, request, metadata, ref deadline, token, observation,
                owner, PeerCall.ItemWidth(this, codec));
        }
        catch (Exception error)
        {
            owner.ObserveOutput(null);
            progress?.FinishAttempt(error);
            attempt?.Complete(error, caller: token, progress: progress, interceptor: request.Budget);
            if (request.Interceptor != null) logical?.Failure?.NextFailed(error);
            throw;
        }
        var producer = Task.CompletedTask;
        bool completed = false;
        Exception? failure = null;
        try
        {
            var plain = request.Plain;
            using var watch = owner.Observe(call.WaitToken, () =>
            {
                // A paused reader may replay this failure after automatic
                // disposal, without re-entering the logical iterator.
                var error = Classify(new OperationCanceledException(call.Token), call, routes.Binding, token);
                return plain != null && error is OperationCanceledException cancelled && cancelled.CancellationToken == token
                    ? PeerChannel.PlainFailure(plain, cancelled) : error;
            });
            await using var reader = call.ReadStream(0, codec, method.ResponseNullable, token).GetAsyncEnumerator(token);
            var started = false;
            while (true)
            {
                try
                {
                    if (!started)
                    {
                        await call.Result.RequestFlush.WaitAsync(call.Token).ConfigureAwait(false);
                        progress?.Stage(RpcFailureStage.Stream);
                        producer = UploadAsync(call, streams);
                        started = true;
                    }
                    if (!await reader.MoveNextAsync().ConfigureAwait(false))
                    {
                        var result = await call.Result.Task.ConfigureAwait(false);
                        completed = true;
                        progress?.Stage(RpcFailureStage.Decode);
                        var tail = result.Read(metadata?.Observation, progress, trailers: true);
                        call.ValidateOutputEnd();
                        using var decoded = DecodeBusiness(tail, call.Token, result.Input);
                        if (!decoded.Bytes.IsEmpty) throw PeerFrame.Protocol();
                        progress?.Reply(null, admission: false);
                        break;
                    }
                }
                catch (Exception error)
                {
                    failure = Classify(error, call, routes.Binding, token);
                    if (ReferenceEquals(error, failure)) throw;
                    throw failure;
                }
                yield return reader.Current;
            }
        }
        finally
        {
            // An early response can wake this reader before Complete stops
            // the upload. Inner disposal also returns straight to a wrapper.
            if (request.Interceptor?.Upload != null) _ = call.StopUpload();
            owner.ObserveOutput(null);
            // The owner may have translated a paused stream's cancellation
            // back to either original caller. Direct physical errors still
            // carry the token of the physical pull, including an interceptor's next.
            var caller = token;
            if (failure == null)
            {
                failure = owner.Failure;
                if (failure is OperationCanceledException cancelled &&
                    request.Budget?.CallerCancellation is { IsCancellationRequested: true } original &&
                    cancelled.CancellationToken == original) caller = original;
            }
            progress?.FinishAttempt(failure);
            attempt?.Complete(failure, abandoned: failure == null && !completed, submitted: call.Submitted,
                caller: caller, progress: progress, interceptor: request.Budget);
            if (request.Interceptor != null && logical?.Failure is { } failureTrace)
            {
                if (failure == null) failureTrace.Stage(RpcFailureStage.Interceptor);
                else failureTrace.NextFailed(failure);
            }
            _ = FinishAsync(call, producer, completed);
        }
    }
}
