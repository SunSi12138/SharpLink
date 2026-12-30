namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal ResolvedCallControl ResolveCallControl(
        SharpLinkMetadata? metadata,
        bool includeClientDefault,
        bool hasMethodTimeout,
        TimeSpan? methodTimeout, SharpLinkParentDeadline parent = default)
    {
        var lifetimeSource = ClientCallLifetimeSource.None;
        return ResolveCallControl(
            metadata,
            includeClientDefault,
            hasMethodTimeout,
            methodTimeout,
            ref lifetimeSource, parent: in parent);
    }

    private ResolvedCallControl ResolveCallControl(
        SharpLinkMetadata? metadata,
        bool includeClientDefault,
        bool hasMethodTimeout,
        TimeSpan? methodTimeout,
        ref ClientCallLifetimeSource lifetimeSource,
        bool allocateSharedLogicalCall = true,
        in SharpLinkParentDeadline parent = default)
    {
        if (methodTimeout is { } configuredMethodTimeout)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(configuredMethodTimeout, TimeSpan.Zero);

        // Capture exactly one client fallback generation at the logical-call creation boundary.
        // Later runtime updates cannot alter this call's selected timeout or frozen deadline.
        var requestTimeoutPolicy = CaptureRequestTimeoutGeneration().Policy;
        // Telemetry detail follows the same next-logical-call boundary. This keeps the logical
        // activity, optional enrichments, delayed stream enumeration, and retry attempts on one
        // immutable detail generation even if the control plane publishes a replacement mid-call.
        var telemetryDetailMode = CaptureTelemetryDetailGeneration().Mode;

        // Method policy overrides the client-wide fallback. These are policy-selection layers,
        // not independent lifetime caps. A parameterless [Timeout] deliberately falls back to
        // the client-wide value even on call shapes that do not otherwise use the client default.
        TimeSpan? selectedTimeout;
        if (hasMethodTimeout && methodTimeout is { } explicitMethodTimeout)
        {
            selectedTimeout = explicitMethodTimeout;
            lifetimeSource = ClientCallLifetimeSource.MethodTimeout;
        }
        else if ((hasMethodTimeout || includeClientDefault) && requestTimeoutPolicy.HasTimeout)
        {
            selectedTimeout = requestTimeoutPolicy.Timeout;
            lifetimeSource = requestTimeoutPolicy.Source.ToLifetimeSource();
        }
        else
        {
            selectedTimeout = null;
            lifetimeSource = ClientCallLifetimeSource.None;
        }

        var timeProvider = _runtimeContext.TimeProvider;
        // Untimed calls have no local anchor to preserve. Inherited deadlines below
        // still observe their own shared-clock or cross-clock projection boundary.
        // Validation reuses timestamps this stage already needs. A local deadline starts with its
        // creation sample; if inherited-deadline comparison observes a later child-clock sample,
        // that newer sample validates whichever deadline wins. The samples that decide whether the
        // request may still be published are deliberately taken later, at pre-registration and in
        // the publication gate, where observing the current clock is the point.
        long validationTimestamp = 0;
        var deadline = default(RpcDeadline);
        if (selectedTimeout is { } timeout)
        {
            validationTimestamp = timeProvider.GetTimestamp();
            deadline = RpcDeadline.Create(timeout, validationTimestamp, timeProvider.TimestampFrequency);
        }

        if (parent.Deadline.HasValue && parent.Clock is { } parentClock)
            ApplyParentDeadline(parent.Deadline, parentClock, timeProvider, ref deadline,
                ref validationTimestamp, ref lifetimeSource);

        // The automatic cap is independent of an explicitly supplied parent. A
        // different, longer explicit parent cannot extend the active peer call.
        if (PeerDeadlines is { } propagation && propagation.Current is { HasValue: true } inbound)
            ApplyParentDeadline(inbound, timeProvider, timeProvider, ref deadline,
                ref validationTimestamp, ref lifetimeSource);

        if (deadline.HasValue && deadline.IsExpired(validationTimestamp))
            throw CreateDeadlineExceededException();
        return new ResolvedCallControl(
            deadline,
            metadata is { Count: > 0 } ? metadata : null,
            deadline.HasValue && allocateSharedLogicalCall
                ? new ClientLogicalCallState()
                : null,
            lifetimeSource,
            telemetryDetailMode,
            timeProvider);
    }

    private static void ApplyParentDeadline(in RpcDeadline parentDeadline, TimeProvider inheritedTimeProvider,
        TimeProvider timeProvider, ref RpcDeadline deadline, ref long validationTimestamp,
        ref ClientCallLifetimeSource lifetimeSource)
    {
        RpcDeadline inheritedDeadline;
        long comparisonTimestamp;
        if (ReferenceEquals(inheritedTimeProvider, timeProvider))
        {
            // One shared monotonic clock already gives us the exact parent boundary. Preserve
            // it directly: converting the parent to a remaining duration and re-anchoring that
            // duration can either double-charge a scheduling gap or extend the parent's hard
            // cap, depending on which side of the two clock reads the gap lands on.
            comparisonTimestamp = timeProvider.GetTimestamp();
            inheritedDeadline = parentDeadline;
            if (inheritedDeadline.IsExpired(comparisonTimestamp))
            {
                lifetimeSource = ClientCallLifetimeSource.InheritedTimeBudget;
                throw CreateDeadlineExceededException();
            }
        }
        else
        {
            // Across genuinely different providers no absolute monotonic timestamp is
            // transferable. Project the observed parent remaining duration onto the child
            // clock, but charge child-clock time consumed while obtaining that observation so
            // the projection can be conservative and can never extend the observed lifetime.
            var projectionStarted = timeProvider.GetTimestamp();
            var inheritedRemaining = parentDeadline.GetRemaining(inheritedTimeProvider);
            comparisonTimestamp = timeProvider.GetTimestamp();
            if (inheritedRemaining <= TimeSpan.Zero)
            {
                lifetimeSource = ClientCallLifetimeSource.InheritedTimeBudget;
                throw CreateDeadlineExceededException();
            }

            var projectionElapsed = SharpLinkTime.GetElapsed(
                projectionStarted,
                comparisonTimestamp,
                timeProvider.TimestampFrequency);
            if (projectionElapsed >= inheritedRemaining)
            {
                lifetimeSource = ClientCallLifetimeSource.InheritedTimeBudget;
                throw CreateDeadlineExceededException();
            }
            inheritedRemaining -= projectionElapsed;
            inheritedDeadline = RpcDeadline.Create(
                inheritedRemaining,
                comparisonTimestamp,
                timeProvider.TimestampFrequency);
        }

        validationTimestamp = comparisonTimestamp;
        if (!deadline.HasValue || inheritedDeadline.IsEarlierOrEqual(deadline, comparisonTimestamp))
        {
            deadline = inheritedDeadline;
            lifetimeSource = ClientCallLifetimeSource.InheritedTimeBudget;
        }
    }

    private ValueTask DelayUntimedRetryAsync(TimeSpan delay, CancellationToken cancellationToken)
        => delay <= SharpLinkTimer.MaximumDelay
            ? DelaySingleUntimedRetryAsync(delay, cancellationToken)
            : DelayRetryInSlicesAsync(delay, cancellationToken);

    private async ValueTask DelaySingleUntimedRetryAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        // The relative delay is itself the only wait. Own the linked lifetime
        // here instead of waiting through separate slicing and deadline frames.
        if (_shutdownCts.IsCancellationRequested)
            throw CreateConnectionClosedException("Client has stopped.");
        // A truly pending single relative timer already registers once on the shutdown token.
        // Keep edge cases with caller cancellation or a sub-ms delay on the linked lifetime.
        using var linkedCancellation = cancellationToken.CanBeCanceled || delay.Ticks < TimeSpan.TicksPerMillisecond
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token)
            : null;
        try
        {
            await Task.Delay(delay, _runtimeContext.TimeProvider, linkedCancellation?.Token ?? _shutdownCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (WasRetryDelayStoppedByClient(cancellationToken))
        {
            throw CreateConnectionClosedException("Client has stopped.");
        }
    }

    private async ValueTask DelayRetryInSlicesAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using var linkedCancellation = LinkRetryDelayCancellation(cancellationToken);
        try
        {
            await SharpLinkTimer.DelayAsync(delay, _runtimeContext.TimeProvider, linkedCancellation.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (WasRetryDelayStoppedByClient(cancellationToken))
        {
            throw CreateConnectionClosedException("Client has stopped.");
        }
    }

    private async Task<bool> DelayRetryWithDeadlineAsync(
        TimeSpan delay, RpcDeadline deadline, CancellationToken cancellationToken)
    {
        if (_shutdownCts.IsCancellationRequested)
            throw CreateConnectionClosedException("Client has stopped.");

        var timeProvider = _runtimeContext.TimeProvider;
        var useOwnedSignal = deadline.HasValue && !cancellationToken.CanBeCanceled &&
            ReferenceEquals(timeProvider, TimeProvider.System) &&
            delay.Ticks >= TimeSpan.TicksPerMillisecond && delay <= SharpLinkTimer.MaximumDelay;
        var shutdownToken = _shutdownCts.Token;
        // Without independent caller cancellation, shutdown is already the complete wait lifetime.
        // The timer still owns and retires its separate physical-delay cancellation source.
        using var linkedCancellation = useOwnedSignal
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdownToken);
        var waitToken = linkedCancellation?.Token ?? shutdownToken;
        try
        {
            var wait = useOwnedSignal
                ? SharpLinkTimer.DelaySingleOwnedWithDeadlineAsync(delay, deadline, timeProvider, waitToken)
                : SharpLinkTimer.DelayAsync(delay, deadline, timeProvider, waitToken);
            return await wait.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (WasRetryDelayStoppedByClient(cancellationToken))
        {
            throw CreateConnectionClosedException("Client has stopped.");
        }
    }

    private CancellationTokenSource LinkRetryDelayCancellation(CancellationToken cancellationToken)
    {
        if (_shutdownCts.IsCancellationRequested)
            throw CreateConnectionClosedException("Client has stopped.");

        return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
    }

    private bool WasRetryDelayStoppedByClient(CancellationToken cancellationToken)
        => _shutdownCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;

    private static SharpLinkException CreateDeadlineExceededException()
        => new(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");

    // The only state that genuinely has to be shared between the participants of one logical call
    // is the deadline-claim arbitration. Every immutable input (frozen deadline, time provider,
    // captured retry generation, telemetry detail) lives on the resolved call control, so this
    // object stays a single mutable flag and cannot drift out of sync with a copied control.
    internal sealed class ClientLogicalCallState : IDeadlineClaimSink
    {
        private int _deadlineClaimed;

        void IDeadlineClaimSink.TryClaimDeadline() => _ = TryClaimDeadline();

        internal bool TryEnterProgress(RpcDeadline deadline, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(timeProvider);
            if (!deadline.HasValue)
                return true;
            if (Volatile.Read(ref _deadlineClaimed) != 0)
                return false;
            if (deadline.IsExpired(timeProvider))
            {
                _ = TryClaimDeadline();
                return false;
            }
            return Volatile.Read(ref _deadlineClaimed) == 0;
        }

        internal bool TryClaimDeadline()
            => Interlocked.CompareExchange(ref _deadlineClaimed, 1, 0) == 0;
    }

    internal enum StaticOneWayPath : byte { None, SingleInput, GeneratedPlain }

    internal readonly record struct ResolvedCallControl(
        RpcDeadline Deadline,
        SharpLinkMetadata? Metadata,
        ClientLogicalCallState? LogicalCall,
        ClientCallLifetimeSource LifetimeSource = ClientCallLifetimeSource.None,
        SharpLinkTelemetryDetailMode TelemetryDetailMode = SharpLinkTelemetryDetailMode.Detailed,
        TimeProvider? TimeProvider = null,
        ClientRetryGeneration? RetryGeneration = null,
        PreparedBindingSite? PreparedSite = null,
        PreparedServerOutputLifetime? OutputLifetime = null,
        SharpLinkClientStreamModuleLeaseOwner? InputLifetime = null)
    {
        internal PreparedBindingSite SiteForDispatch => PreparedSite ?? PreparedBindingSite.Unprepared;
        internal RpcGeneratedUnaryInterceptors? TypedInterceptors { get; init; }
        internal bool HasTimedInterceptedRetry =>
            TypedInterceptors is not null && Deadline.HasValue && RetryGeneration is { Enabled: true };
        internal StaticOneWayPath OneWayPath { get; init; }
        internal int LocalMethodSlot { get; init; }
    }
}
