namespace SharpLink.Server;

internal sealed partial class SharpLinkServer : ISharpLinkServerAdmissionControl
{
    private static Action<SharpLinkServer, long, AdmissionProgram>? s_afterAdmissionPublicationReadForTests;
    private static Action<SharpLinkServer, long, AdmissionProgram?>? s_afterAdmissionCaptureForTests;
    private static Action<SharpLinkServer, AdmissionProgram>? s_afterAdmissionCandidateBuiltForTests;
    private static Action<SharpLinkServer, AdmissionProgram?>? s_beforeAdmissionPublicationLockForTests;

    private AdmissionProgram _admissionProgram = AdmissionProgram.Uninitialized;

    /// <summary>
    /// Deterministic stale-read probe. It runs after the current publication pointer is read and
    /// before TryAcquireUse performs the retired-bit/use-count CAS.
    /// </summary>
    internal static Action<SharpLinkServer, long, AdmissionProgram>? AfterAdmissionPublicationReadForTests
    {
        get => Volatile.Read(ref s_afterAdmissionPublicationReadForTests);
        set => Volatile.Write(ref s_afterAdmissionPublicationReadForTests, value);
    }

    internal static Action<SharpLinkServer, long, AdmissionProgram?>? AfterAdmissionCaptureForTests
    {
        get => Volatile.Read(ref s_afterAdmissionCaptureForTests);
        set => Volatile.Write(ref s_afterAdmissionCaptureForTests, value);
    }

    /// <summary>
    /// Deterministic control-plane probe. It runs after a public enable/update candidate is fully
    /// built and before the lifecycle writer lock is entered.
    /// </summary>
    internal static Action<SharpLinkServer, AdmissionProgram>? AfterAdmissionCandidateBuiltForTests
    {
        get => Volatile.Read(ref s_afterAdmissionCandidateBuiltForTests);
        set => Volatile.Write(ref s_afterAdmissionCandidateBuiltForTests, value);
    }

    /// <summary>
    /// Deterministic writer probe. A null program represents disable publication.
    /// </summary>
    internal static Action<SharpLinkServer, AdmissionProgram?>? BeforeAdmissionPublicationLockForTests
    {
        get => Volatile.Read(ref s_beforeAdmissionPublicationLockForTests);
        set => Volatile.Write(ref s_beforeAdmissionPublicationLockForTests, value);
    }

    internal AdmissionProgram? CurrentAdmissionProgramForTests
    {
        get
        {
            var publication = ReadAdmissionPublication();
            return publication.IsEnabled ? publication : null;
        }
    }

    internal AdmissionProgram? OwnedAdmissionProgramForTests => _admissionController?.Program;

    internal AdmissionStateKernel? AdmissionStateKernelForTests => _admissionController?.Kernel;

    internal AdmissionProgram? CaptureAdmissionProgramForTests(long requestId = 0)
        => CaptureAdmissionProgram(requestId);

    internal AdmissionProgram CreateAdmissionProgramForTests(
        Action<SharpLinkAdmissionControlOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var kernel = GetAdmissionKernel();
        return kernel.CreateProgram(ConfigureAdmissionOptions(configure), _staticManifests);
    }

    internal AdmissionProgram? PublishAdmissionProgramForTests(AdmissionProgram? program)
    {
        var result = TryPublishAdmissionProgram(program, AdmissionPublicationIntent.TestReplacement, out var previous);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message);
        return previous;
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkServerAdmissionControl.TryEnableAdmissionControl(
        Action<SharpLinkAdmissionControlOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var kernel = GetAdmissionKernel();
        if (!kernel.TryCreateProgram(ConfigureAdmissionOptions(configure), _staticManifests, out var candidate))
            return AdmissionPublicationClosed();

        try
        {
            Volatile.Read(ref s_afterAdmissionCandidateBuiltForTests)?.Invoke(this, candidate);
            return TryPublishAdmissionProgram(candidate, AdmissionPublicationIntent.Enable, out _);
        }
        catch
        {
            candidate.Retire();
            throw;
        }
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkServerAdmissionControl.TryUpdateAdmissionControl(
        Action<SharpLinkAdmissionControlOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        AdmissionProgram source;
        lock (_registryGate)
        {
            if (IsRuntimeConfigurationPublicationClosed(CurrentState))
                return AdmissionPublicationClosed();

            source = ReadAdmissionPublication();
            if (!source.IsEnabled)
                return ModeConflict("Admission control must be enabled before it can be updated.");
            if (!source.TryAcquireUse())
            {
                if (_admissionController?.Kernel.IsDraining == true)
                    return AdmissionPublicationClosed();
                throw new InvalidOperationException("The current admission publication could not be acquired.");
            }
        }

        AdmissionProgram? candidate = null;
        try
        {
            var kernel = GetAdmissionKernel();
            if (!kernel.TryCreateUpdateProgram(
                source, ConfigureAdmissionOptions(configure), _staticManifests, out candidate, out var updatePlan))
            {
                return AdmissionPublicationClosed();
            }

            Volatile.Read(ref s_afterAdmissionCandidateBuiltForTests)?.Invoke(this, candidate);
            return TryPublishAdmissionProgram(
                candidate,
                AdmissionPublicationIntent.Update,
                out _,
                source,
                updatePlan);
        }
        catch
        {
            candidate?.Retire();
            throw;
        }
        finally
        {
            source.ReleaseUse();
        }
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkServerAdmissionControl.TryDisableAdmissionControl()
        => TryPublishAdmissionProgram(null, AdmissionPublicationIntent.Disable, out _);

    private AdmissionStateKernel GetAdmissionKernel()
        => _admissionController?.Kernel ??
            throw new InvalidOperationException("Server admission lifecycle owner is unavailable.");

    private static SharpLinkAdmissionControlOptions ConfigureAdmissionOptions(
        Action<SharpLinkAdmissionControlOptions> configure)
    {
        var options = new SharpLinkAdmissionControlOptions();
        configure(options);
        options.Validate();
        return options;
    }

    private static SharpLinkRuntimeConfigurationUpdateResult AdmissionPublicationClosed()
        => LifecycleClosed("Admission publication is sealed because the server is stopping.");

    private SharpLinkRuntimeConfigurationUpdateResult TryPublishAdmissionProgram(
        AdmissionProgram? program,
        AdmissionPublicationIntent intent,
        out AdmissionProgram? previousProgram,
        AdmissionProgram? expectedSource = null,
        AdmissionUpdatePlan? updatePlan = null)
    {
        previousProgram = null;
        var lifecycle = _admissionController ??
            throw new InvalidOperationException("Server admission lifecycle owner is unavailable.");
        if (program is not null && !ReferenceEquals(program.Kernel, lifecycle.Kernel))
            throw new InvalidOperationException("Admission program belongs to a different server state kernel.");

        Volatile.Read(ref s_beforeAdmissionPublicationLockForTests)?.Invoke(this, program);

        lock (_registryGate)
        {
            if (IsRuntimeConfigurationPublicationClosed(CurrentState))
            {
                program?.Retire();
                return AdmissionPublicationClosed();
            }
            if (program is { IsRetired: true })
                throw new InvalidOperationException("A retired admission program cannot be published again.");

            var replacement = program ?? AdmissionProgram.Disabled;
            var previous = ReadAdmissionPublication();

            if (intent == AdmissionPublicationIntent.Enable && previous.IsEnabled)
            {
                program!.Retire();
                return PublicationConflict("Admission control is already enabled.");
            }
            if (intent == AdmissionPublicationIntent.Disable && !previous.IsEnabled)
                return SharpLinkRuntimeConfigurationUpdateResult.Success();
            if (intent == AdmissionPublicationIntent.Update)
            {
                if (program is null || expectedSource is null || updatePlan is null)
                    throw new InvalidOperationException("Admission update publication is incomplete.");
                if (!previous.IsEnabled)
                {
                    program.Retire();
                    return ModeConflict("Admission control was disabled while the update candidate was being prepared.");
                }
                if (!ReferenceEquals(previous, expectedSource))
                {
                    program.Retire();
                    return PublicationConflict("Admission control changed while the update candidate was being prepared.");
                }
            }
            // Refresh lineage only from the actual current publication. Candidate construction and
            // losing writers never become compatibility sources for later re-enable operations.
            if (previous.IsEnabled)
            {
                lifecycle.Kernel.RecordPublishedConcurrencyLineage(previous.Controller);
                lifecycle.Kernel.RecordPublishedRateLineage(previous.Controller);
                lifecycle.Kernel.RecordPublishedPartitionLineage(previous.Controller);
            }

            previousProgram = previous.IsEnabled ? previous : null;
            if (ReferenceEquals(previous, replacement))
                return SharpLinkRuntimeConfigurationUpdateResult.Success();

            if (intent == AdmissionPublicationIntent.Update && updatePlan!.RequiresTargetCommit)
            {
                lifecycle.Kernel.BeginConcurrencyTargetCommit();
                try
                {
                    updatePlan.Commit(lifecycle.Kernel.AfterConcurrencyResizeForTests);
                    Volatile.Write(ref _admissionProgram, replacement);
                }
                finally
                {
                    lifecycle.Kernel.CompleteConcurrencyTargetCommit();
                }

                replacement.Controller.GrantConcurrencyWaitersAfterTargetCommit();
            }
            else
            {
                if (intent == AdmissionPublicationIntent.Update)
                    updatePlan!.Commit(lifecycle.Kernel.AfterConcurrencyResizeForTests);
                Volatile.Write(ref _admissionProgram, replacement);
            }

            if (replacement.IsEnabled)
            {
                // Dynamic FixedWindow target state is deliberately published after the immutable
                // program pointer. Candidate preparation and update-plan commit can therefore never
                // make a queued/new target visible to requests still bound to the old publication.
                replacement.Controller.PublishRateTargets();
                lifecycle.Kernel.RecordPublishedConcurrencyLineage(replacement.Controller);
                lifecycle.Kernel.RecordPublishedRateLineage(replacement.Controller);
                lifecycle.Kernel.RecordPublishedPartitionLineage(replacement.Controller);
            }
            else if (intent == AdmissionPublicationIntent.Update)
            {
                // An update cannot publish Disabled today, but keep current-lineage semantics explicit
                // if that invariant changes in a future slice.
                lifecycle.Kernel.RecordPublishedPartitionLineage(replacement.Controller);
            }
            if (previous.IsEnabled)
                previous.Retire();
        }
        return SharpLinkRuntimeConfigurationUpdateResult.Success();
    }

    private AdmissionProgram? CaptureAdmissionProgram(long requestId)
    {
        while (true)
        {
            var publication = ReadAdmissionPublication();
            if (!publication.IsEnabled)
            {
                Volatile.Read(ref s_afterAdmissionCaptureForTests)?.Invoke(this, requestId, null);
                return null;
            }

            Volatile.Read(ref s_afterAdmissionPublicationReadForTests)?.Invoke(this, requestId, publication);
            if (!publication.TryAcquireUse())
            {
                if (_admissionController?.Kernel.IsDraining == true)
                    return null;
                continue;
            }

            try
            {
                Volatile.Read(ref s_afterAdmissionCaptureForTests)?.Invoke(this, requestId, publication);
                return publication;
            }
            catch
            {
                publication.ReleaseUse();
                throw;
            }
        }
    }

    private AdmissionProgram ReadAdmissionPublication()
    {
        var publication = Volatile.Read(ref _admissionProgram);
        if (!ReferenceEquals(publication, AdmissionProgram.Uninitialized))
            return publication;

        var initial = _admissionController?.Program ?? AdmissionProgram.Disabled;
        var observed = Interlocked.CompareExchange(
            ref _admissionProgram,
            initial,
            AdmissionProgram.Uninitialized);
        return ReferenceEquals(observed, AdmissionProgram.Uninitialized)
            ? initial
            : observed;
    }

    private enum AdmissionPublicationIntent
    {
        Enable,
        Update,
        Disable,
        TestReplacement
    }
}
