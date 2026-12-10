using System.Net;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

[NotInParallel]
public sealed class SharpLinkServerRuntimeConfigurationResultTests
{
    [Test]
    public async Task CallCapacityTryPathShouldPreservePublicationOnValidationAndLifecycleRejection()
    {
        await using var server = CreateCapacityServer(2, 4);
        var publicServer = (ISharpLinkServer)server;

        var capacity = (ISharpLinkServerCallCapacityControl)publicServer;
        var published = capacity.TryUpdateCallCapacity(3, 6);
        Ensure(published.Succeeded,
            "valid call-capacity candidate should publish through the structured path");
        Ensure(server.MaxConcurrentCallsPerConnectionForDiagnostics == 3 &&
               server.MaxConcurrentCallsPerServerForDiagnostics == 6,
            "successful structured update should publish both capacity fields atomically");

        var invalid = CaptureException(() => publicServer.TryUpdateCallCapacity(0, 8));
        Ensure(invalid is ArgumentOutOfRangeException,
            "invalid capacity remains a parameter exception");
        Ensure(server.MaxConcurrentCallsPerConnectionForDiagnostics == 3 &&
               server.MaxConcurrentCallsPerServerForDiagnostics == 6,
            "invalid candidate must publish nothing");

        await server.StopAsync(TimeSpan.Zero);
        var rejected = publicServer.TryUpdateCallCapacity(4, 8);
        Ensure(!rejected.Succeeded &&
               rejected.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
            "post-Stop capacity publication should be a structured lifecycle rejection");
        Ensure(server.MaxConcurrentCallsPerConnectionForDiagnostics == 3 &&
               server.MaxConcurrentCallsPerServerForDiagnostics == 6,
            "lifecycle rejection must not mutate call-capacity state");
    }

    [Test]
    public async Task AdmissionModeCheckShouldYieldToClosedLifecycle()
    {
        await using var server = CreateAdmissionServer();
        var publicServer = (ISharpLinkServer)server;

        var calls = 0;
        var modeConflict = publicServer.TryUpdateAdmissionControl(options =>
        {
            calls++;
            options.Global.UseConcurrency(1);
        });
        Ensure(!modeConflict.Succeeded &&
               modeConflict.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.ModeConflict &&
               calls == 0,
            "disabled admission should report a mode conflict before running configure");

        var capability = (ISharpLinkServerAdmissionControl)publicServer;
        Ensure(capability.TryDisableAdmissionControl().Succeeded, "disabling an already disabled policy is a no-op");
        Ensure(capability.TryEnableAdmissionControl(options => options.Global.UseConcurrency(1)).Succeeded,
            "direct capability must support enable");
        var current = server.CurrentAdmissionProgramForTests;
        var callbackFailure = new InvalidOperationException("user configure failed");
        var exception = CaptureException(() => publicServer.TryUpdateAdmissionControl(_ => throw callbackFailure));
        Ensure(ReferenceEquals(exception, callbackFailure) && ReferenceEquals(server.CurrentAdmissionProgramForTests, current),
            "configure exceptions retain identity and must not change the publication");
        var attachFailure = new ObjectDisposedException("external dependency");
        try
        {
            AdmissionProgram.BeforeProgramAttachForTests = () => throw attachFailure;
            Ensure(ReferenceEquals(CaptureException(() => publicServer.TryUpdateAdmissionControl(
                       options => options.Global.UseConcurrency(2))), attachFailure) &&
                   ReferenceEquals(server.CurrentAdmissionProgramForTests, current),
                "a non-kernel ObjectDisposedException during construction still escapes unchanged");
        }
        finally
        {
            AdmissionProgram.BeforeProgramAttachForTests = null;
        }

        var rejectedEnable = publicServer.TryEnableAdmissionControl(options => options.Global.UseConcurrency(2));
        Ensure(rejectedEnable.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.PublicationConflict &&
               ReferenceEquals(server.CurrentAdmissionProgramForTests, current),
            "an already enabled policy rejects a new enable without publication");
        await AssertPreparedAdmissionUpdateLosingToReplacementAsync(server, publicServer);
        await server.StopAsync(TimeSpan.Zero);
        var lifecycleClosed = publicServer.TryUpdateAdmissionControl(options =>
            options.Global.UseConcurrency(1));
        Ensure(!lifecycleClosed.Succeeded &&
               lifecycleClosed.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
            "after Stop, lifecycle seal should take precedence over admission mode conflict");
        Ensure(publicServer.TryEnableAdmissionControl(options => options.Global.UseConcurrency(1)).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               publicServer.TryDisableAdmissionControl().FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
            "typed enable and disable must report kernel or publication closure without throwing");
        Ensure(CaptureException(() => publicServer.EnableAdmissionControl(options => options.Global.UseConcurrency(1)))
                   is InvalidOperationException,
            "legacy enable still throws for an expected shutdown refusal");
    }

    [Test]
    public async Task AdmissionUpdateRacingStopShouldReturnLifecycleClosedAndNeverPublishCandidate()
    {
        await AssertAdmissionUpdateRacingStopAsync(stopDuringConfigure: false);
        await AssertAdmissionUpdateRacingStopAsync(stopDuringConfigure: true);
        await AssertPendingEnableRegistrationRacingStopAsync();
    }

    private static async Task AssertAdmissionUpdateRacingStopAsync(bool stopDuringConfigure)
    {
        await using var server = CreateAdmissionServer();
        var publicServer = (ISharpLinkServer)server;
        var enabled = publicServer.TryEnableAdmissionControl(options =>
            options.Global.UseConcurrency(1));
        Ensure(enabled.Succeeded, "test requires an enabled admission generation");
        var original = server.CurrentAdmissionProgramForTests
            ?? throw new Exception("enabled admission program was not published");
        var kernel = original.Kernel;
        using var beforePublication = new ManualResetEventSlim();
        using var releaseCandidate = new ManualResetEventSlim();
        AdmissionProgram? updateCandidate = null;
        var configureCalls = 0;
        Task<SharpLinkRuntimeConfigurationUpdateResult>? updateTask = null;

        void WaitAtBarrier()
        {
            beforePublication.Set();
            if (!releaseCandidate.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("structured admission update release timed out");
        }

        try
        {
            SharpLinkServer.BeforeAdmissionPublicationLockForTests = (owner, candidate) =>
            {
                if (!ReferenceEquals(owner, server) || candidate is null)
                    return;
                updateCandidate = candidate;
                if (!stopDuringConfigure)
                    WaitAtBarrier();
            };

            updateTask = Task.Run(() => publicServer.TryUpdateAdmissionControl(options =>
            {
                configureCalls++;
                if (stopDuringConfigure)
                    WaitAtBarrier();
                options.Global.UseConcurrency(2);
            }));
            Ensure(beforePublication.Wait(TimeSpan.FromSeconds(5)),
                "the configure or publication barrier must be outside the registry gate");

            var stopTask = server.StopAsync(TimeSpan.Zero).AsTask();
            await WaitUntilAsync(() => kernel.IsDraining,
                "Stop must seal admission before the prepared update resumes");
            releaseCandidate.Set();

            var result = await updateTask.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!result.Succeeded &&
                   result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
                "update linearized after Stop seal must return LifecycleClosed");
            Ensure(configureCalls == 1, "configure must run exactly once despite the lifecycle refusal");
            if (stopDuringConfigure)
            {
                Ensure(updateCandidate is null, "sealed kernel must not build a candidate after configure");
            }
            else
            {
                Ensure(updateCandidate is { IsRetired: true },
                    "rejected prepared candidate must be retired rather than published");
                Ensure(!ReferenceEquals(server.CurrentAdmissionProgramForTests, updateCandidate),
                    "rejected candidate must never become the active publication");
            }

            await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            SharpLinkServer.BeforeAdmissionPublicationLockForTests = null;
            releaseCandidate.Set();
            if (updateTask is { IsCompleted: false })
                await updateTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task AssertPendingEnableRegistrationRacingStopAsync()
    {
        await using var server = CreateAdmissionServer();
        var publicServer = (ISharpLinkServer)server;
        var kernel = server.AdmissionStateKernelForTests!;
        using var aboutToAttach = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task<SharpLinkRuntimeConfigurationUpdateResult>? enable = null;
        try
        {
            AdmissionProgram.BeforeProgramAttachForTests = () =>
            {
                aboutToAttach.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("structured admission attach release timed out");
            };

            enable = Task.Run(() => publicServer.TryEnableAdmissionControl(options => options.Global.UseConcurrency(1)));
            Ensure(aboutToAttach.Wait(TimeSpan.FromSeconds(5)),
                "Enable has prepared bindings but has not registered any program");
            Ensure(kernel.RuleStateCount == 1 && kernel.LiveProgramCount == 0,
                "the candidate must be bound, not registered, at the deterministic seam");

            await server.StopAsync(TimeSpan.Zero).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(kernel.IsDraining && kernel.RuleStateCount == 0 && kernel.LiveProgramCount == 0,
                "real Stop must finish without waiting for the unregistered program");
            release.Set();
            var outcome = await enable.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(outcome.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
                   server.CurrentAdmissionProgramForTests is null && kernel.LiveProgramCount == 0 &&
                   kernel.RetiredProgramCount == 0 && kernel.RuleStateCount == 0,
                "late kernel registration cannot throw, publish, or retain the candidate");
        }
        finally
        {
            AdmissionProgram.BeforeProgramAttachForTests = null;
            release.Set();
            if (enable is { IsCompleted: false })
                await enable.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task AssertPreparedAdmissionUpdateLosingToReplacementAsync(
        SharpLinkServer server,
        ISharpLinkServer publicServer)
    {
        using var aboutToPublish = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocked = 0;
        AdmissionProgram? losingCandidate = null;
        Task<SharpLinkRuntimeConfigurationUpdateResult>? attempted = null;

        try
        {
            SharpLinkServer.BeforeAdmissionPublicationLockForTests = (owner, program) =>
            {
                if (!ReferenceEquals(owner, server) || program is null || Interlocked.Exchange(ref blocked, 1) != 0)
                    return;
                losingCandidate = program;
                aboutToPublish.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("structured admission publication release timed out");
            };

            attempted = Task.Run(() => publicServer.TryUpdateAdmissionControl(
                options => options.Global.UseConcurrency(2)));
            Ensure(aboutToPublish.Wait(TimeSpan.FromSeconds(5)), "the losing candidate must be fully prepared");

            await Task.Run(() => publicServer.UpdateAdmissionControl(options => options.Global.UseConcurrency(3)))
                .WaitAsync(TimeSpan.FromSeconds(5));
            var winner = server.CurrentAdmissionProgramForTests;
            release.Set();
            var result = await attempted.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.PublicationConflict &&
                   ReferenceEquals(server.CurrentAdmissionProgramForTests, winner) &&
                   losingCandidate is { IsRetired: true, IsReclaimed: true, ReclaimCount: 1 },
                "the legacy replacement wins without partial publication or a leaked typed candidate");
        }
        finally
        {
            SharpLinkServer.BeforeAdmissionPublicationLockForTests = null;
            release.Set();
            if (attempted is { IsCompleted: false })
                await attempted.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static SharpLinkServer CreateCapacityServer(
        int maxConcurrentCallsPerConnection,
        int maxConcurrentCallsPerServer)
        => (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = maxConcurrentCallsPerConnection;
                options.FlowControl.MaxConcurrentCallsPerServer = maxConcurrentCallsPerServer;
            })
            .UseTransport(new IdleListener())
            .Build();

    private static SharpLinkServer CreateAdmissionServer()
        => (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .Build();

    private static Exception CaptureException(Action action)
    {
        try
        {
            action();
            throw new Exception("expected exception");
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (!condition())
                await Task.Delay(10, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new Exception($"assert failed: {scenario}");
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"assert failed: {message}");
    }

    private sealed class IdleListener : IServerTransportListener
    {
        public EndPoint? LocalEndPoint => null;

        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<ITransportConnection>(new NotSupportedException());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
