namespace SharpLink.IntegrationTests;

public sealed class DynamicAdmissionRuntimeControlTests
{
    [Test]
    [NotInParallel]
    public async Task InitiallyDisabledPublicEnableShouldGovernNextRequest()
    {
        await using var harness = await Harness.CreateAsync();
        var service = await harness.ClientA.PrepareTestServiceAsync<ITestService>();
        var publicServer = (ISharpLinkServer)harness.Server;
        Ensure(publicServer.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).Succeeded,
            "typed enable must publish a generation for future RPCs");
        var program = harness.Server.CurrentAdmissionProgramForTests
            ?? throw new Exception("public enable must publish an admission program");
        var held = await program.Controller.AcquireAsync(
            CreateAdmissionContext(), 1, allowQueue: false, CancellationToken.None);
        Ensure(held.IsAcquired, "test must occupy the newly enabled global permit");

        try
        {
            var failure = await CaptureFailureAsync(
                service.AddAsync(20, 22).AsTask());
            Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted },
                "request captured after public enable returns must be governed by the new program");
        }
        finally
        {
            held.Lease!.Dispose();
        }

        Ensure(await service.AddAsync(20, 22) == 42,
            "connection must remain reusable after controlled admission rejection");
        publicServer.DisableAdmissionControl().RequirePublished();
        await WaitUntilAsync(() => program.IsReclaimed,
            "disabled public generation reclaims after its final request releases");
        AssertKernelEmpty(harness.Server.AdmissionStateKernelForTests!, "enable/disable request path");
    }

    [Test]
    [NotInParallel]
    public async Task RequestCapturedDisabledShouldRemainBypassWhenPublicEnablePublishes()
    {
        await using var harness = await Harness.CreateAsync();
        var service = await harness.ClientA.PrepareTestServiceAsync<ITestService>();
        var publicServer = (ISharpLinkServer)harness.Server;
        AdmissionDecision held = default;
        AdmissionProgram? replacement = null;
        var hookCount = 0;

        try
        {
            SharpLinkServer.AfterAdmissionCaptureForTests = (owner, _, observed) =>
            {
                if (!ReferenceEquals(owner, harness.Server) || observed is not null ||
                    Interlocked.Exchange(ref hookCount, 1) != 0)
                    return;

                publicServer.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
                replacement = owner.CurrentAdmissionProgramForTests
                    ?? throw new Exception("public enable must publish inside the capture seam");
                held = replacement.Controller.AcquireAsync(
                    CreateAdmissionContext(), 1, allowQueue: false, CancellationToken.None)
                    .GetAwaiter().GetResult();
                Ensure(held.IsAcquired, "test must occupy the newly published permit");
            };

            Ensure(await service.AddAsync(20, 22) == 42,
                "request that captured disabled must bypass the later public enable");
            Ensure(replacement is not null,
                "capture seam must have published the public enabled generation");
            SharpLinkServer.AfterAdmissionCaptureForTests = null;

            var nextFailure = await CaptureFailureAsync(
                service.AddAsync(20, 22).AsTask());
            Ensure(nextFailure is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted },
                "next request must observe the public enabled publication");
        }
        finally
        {
            SharpLinkServer.AfterAdmissionCaptureForTests = null;
            held.Lease?.Dispose();
            publicServer.DisableAdmissionControl().RequirePublished();
        }

        if (replacement is not null)
        {
            await WaitUntilAsync(() => replacement.IsReclaimed,
                "public replacement must reclaim after disable and final use release");
        }
        AssertKernelEmpty(harness.Server.AdmissionStateKernelForTests!, "disabled-capture transition");
    }

    [Test]
    [NotInParallel]
    public async Task PublicDisableShouldBypassNextRequestWhileCapturedActiveRequestCompletes()
    {
        TestService.ResetBlockingAdd();
        await using var harness = await Harness.CreateAsync(
            admissionConfigure: options => options.Global.UseConcurrency(1));
        var service = await harness.ClientA.PrepareTestServiceAsync<ITestService>();
        var secondService = await harness.ClientB.PrepareTestServiceAsync<ITestService>();
        var publicServer = (ISharpLinkServer)harness.Server;
        var original = harness.Server.CurrentAdmissionProgramForTests!;
        var active = service.BlockingAddAsync(1, 1, CancellationToken.None).AsTask();

        try
        {
            await TestService.WaitForBlockingAddStartedAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(publicServer.DisableAdmissionControl().Succeeded,
                "typed disable must succeed during an active invocation");
            publicServer.DisableAdmissionControl().RequirePublished();
            Ensure(original.IsRetired && !original.IsReclaimed && original.ActiveUses == 1,
                "disable must retire the current program without cancelling its captured active request");
            Ensure(await secondService.AddAsync(20, 22) == 42,
                "request captured after disable returns must bypass admission immediately");
            Ensure(!active.IsCompleted,
                "public disable must not cancel the already-admitted active request");
        }
        finally
        {
            TestService.ReleaseBlockingAdd();
        }

        Ensure(await active.WaitAsync(TimeSpan.FromSeconds(5)) == 2,
            "old-generation active request must complete normally after disable");
        await WaitUntilAsync(() => original.IsReclaimed,
            "old active generation reclaims on terminal release");
        Ensure(original.ReclaimCount == 1 && original.DuplicateReleaseAttempts == 0,
            "old active generation must reclaim and release exactly once");
        AssertKernelEmpty(harness.Server.AdmissionStateKernelForTests!, "active disable");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueuedOldGenerationShouldContinueAfterPublicDisable(bool oneWay)
    {
        TestService.ResetBlockingAdd();
        TestService.ResetNotify();
        await using var harness = await Harness.CreateAsync(
            admissionConfigure: options =>
            {
                options.Global.UseConcurrency(1);
                options.QueueOneWayCalls = true;
                options.MaxQueuedCalls = 2;
                options.MaxQueuedBytes = 64 * 1024;
                options.MaxQueueDelay = TimeSpan.FromSeconds(10);
            });
        var service = await harness.ClientA.PrepareTestServiceAsync<ITestService>();
        var secondService = await harness.ClientB.PrepareTestServiceAsync<ITestService>();
        var publicServer = (ISharpLinkServer)harness.Server;
        var original = harness.Server.CurrentAdmissionProgramForTests!;
        var active = service.BlockingAddAsync(1, 1, CancellationToken.None).AsTask();
        Task<int>? queuedTwoWay = null;

        try
        {
            await TestService.WaitForBlockingAddStartedAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (oneWay)
                await service.NotifyAsync("runtime-disable-queued");
            else
                queuedTwoWay = service.AddAsync(20, 22).AsTask();

            await WaitUntilAsync(() => original.Controller.QueuedCalls == 1,
                "target request must enter the enabled generation queue before disable");
            publicServer.DisableAdmissionControl().RequirePublished();
            Ensure(original.IsRetired && !original.IsReclaimed && original.ActiveUses == 2,
                "active and queued captures must keep the retired generation alive");
            Ensure(await secondService.AddAsync(3, 4) == 7,
                "new request must bypass admission while old queued work remains retained");

            TestService.ReleaseBlockingAdd();
            Ensure(await active.WaitAsync(TimeSpan.FromSeconds(5)) == 2,
                "old-generation active owner completes");
            if (oneWay)
            {
                await TestService.WaitForNotifyAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Ensure(TestService.NotifyCount == 1,
                    "queued one-way capture must execute after its old permit becomes available");
            }
            else
            {
                Ensure(await queuedTwoWay!.WaitAsync(TimeSpan.FromSeconds(5)) == 42,
                    "queued two-way capture must execute after its old permit becomes available");
            }

            await WaitUntilAsync(() => original.IsReclaimed,
                "retired queued generation must reclaim after final queued completion");
            Ensure(original.ReclaimCount == 1 && original.DuplicateReleaseAttempts == 0,
                "queued retirement must reclaim and release exactly once");
            AssertKernelEmpty(harness.Server.AdmissionStateKernelForTests!, "queued disable");
        }
        finally
        {
            TestService.ReleaseBlockingAdd();
            await ObserveTerminalAsync(active);
            if (queuedTwoWay is not null)
                await ObserveTerminalAsync(queuedTwoWay);
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ServerCallCapacityShouldRemainEnforcedAfterRuntimeAdmissionDisable(bool perConnection)
    {
        TestService.ResetBlockingAdd();
        await using var harness = await Harness.CreateAsync(
            serverRuntimeConfigure: options =>
            {
                if (perConnection)
                    options.FlowControl.MaxConcurrentCallsPerConnection = 1;
                else
                    options.FlowControl.MaxConcurrentCallsPerServer = 1;
            },
            admissionConfigure: options => options.Global.UseConcurrency(2));
        var service = await harness.ClientA.PrepareTestServiceAsync<ITestService>();
        var rejectedClient = perConnection ? harness.ClientA : harness.ClientB;
        var rejectedService = perConnection ? service : await rejectedClient.PrepareTestServiceAsync<ITestService>();
        var connection = ((SharpLinkClient)rejectedClient).GetVersionConnections().Single();
        var sessionId = connection.ObservedSession?.PhysicalSessionId;
        Ensure(sessionId is { } physical && physical != Guid.Empty, "the rejection must exercise a real TCP session");
        var publicServer = (ISharpLinkServer)harness.Server;
        var active = service.BlockingAddAsync(1, 1, CancellationToken.None).AsTask();

        try
        {
            await TestService.WaitForBlockingAddStartedAsync().WaitAsync(TimeSpan.FromSeconds(5));
            publicServer.DisableAdmissionControl().RequirePublished();
            var first = await CaptureFailureAsync(rejectedService.AddAsync(20, 22).AsTask());
            var second = await CaptureFailureAsync(rejectedService.AddAsync(20, 22).AsTask());
            Ensure(IsExpectedCapacityRejection(first, perConnection) && IsExpectedCapacityRejection(second, perConnection) &&
                !ReferenceEquals(first, second),
                "each hard-cap rejection must publish its original wire reason and a fresh exception");
        }
        finally
        {
            TestService.ReleaseBlockingAdd();
        }

        Ensure(await active.WaitAsync(TimeSpan.FromSeconds(5)) == 2,
            "resource-governor owner must complete normally");
        await WaitUntilAsync(() => harness.Server.ActiveCallCountForDiagnostics == 0,
            "active call releases its server capacity before the recovery request");
        Ensure(await rejectedService.AddAsync(20, 22) == 42 && connection.ObservedSession?.PhysicalSessionId == sessionId,
            "the same connection must remain reusable after controlled call-capacity rejection");
        AssertKernelEmpty(harness.Server.AdmissionStateKernelForTests!, "runtime-disabled resource governor");
    }

    [Test]
    [NotInParallel]
    public async Task QueuedGrantShouldReportHardCapacityAndReleaseItsAdmissionLease()
    {
        TestService.ResetBlockingAdd();
        await using var harness = await Harness.CreateAsync(
            serverRuntimeConfigure: options => options.FlowControl.MaxConcurrentCallsPerServer = 1);
        var activeService = await harness.ClientA.PrepareTestServiceAsync<ITestService>();
        var queuedService = await harness.ClientB.PrepareTestServiceAsync<ITestService>();
        var active = activeService.BlockingAddAsync(1, 1, CancellationToken.None).AsTask();
        Task<int>? queued = null;
        try
        {
            await TestService.WaitForBlockingAddStartedAsync().WaitAsync(TimeSpan.FromSeconds(5));
            ((ISharpLinkServer)harness.Server).EnableAdmissionControl(options =>
            {
                options.Global.UseConcurrency(1);
                options.MaxQueuedCalls = 2;
                options.MaxQueuedBytes = 64 * 1024;
                options.MaxQueueDelay = TimeSpan.FromSeconds(10);
            }).RequirePublished();
            var program = harness.Server.CurrentAdmissionProgramForTests!;
            var held = await program.Controller.AcquireAsync(
                CreateAdmissionContext(), 1, allowQueue: false, CancellationToken.None);
            Ensure(held.IsAcquired, "a separate admission permit must force the actual request into the queue");
            var lease = held.Lease;
            try
            {
                queued = queuedService.AddAsync(20, 22).AsTask();
                await WaitUntilAsync(() => program.Controller.QueuedCalls == 1,
                    "the request must be queued before releasing its admission permit");
                lease!.Dispose();
                lease = null;
                var failure = await CaptureFailureAsync(queued);
                Ensure(IsExpectedCapacityRejection(failure, perConnection: false) &&
                    !active.IsCompleted && harness.Server.ActiveCallCountForDiagnostics == 1,
                    "the queued grant must report hard capacity without using the occupied dispatch permit");
                var kernel = harness.Server.AdmissionStateKernelForTests!;
                await WaitUntilAsync(() => kernel.ActivePermits == 0 && kernel.QueuedCalls == 0 && kernel.QueuedBytes == 0,
                    "the rejected queued grant must return its admission lease and retained bytes");
            }
            finally
            {
                lease?.Dispose();
            }
        }
        finally
        {
            TestService.ReleaseBlockingAdd();
            await ObserveTerminalAsync(active);
            if (queued is not null)
                await ObserveTerminalAsync(queued);
        }

        Ensure(await active == 2, "the original dispatch owner still completes");
        await WaitUntilAsync(() => harness.Server.ActiveCallCountForDiagnostics == 0,
            "wait for the original dispatch permit to return");
        Ensure(await queuedService.AddAsync(20, 22) == 42, "the queued client must remain usable");
    }

    private static bool IsExpectedCapacityRejection(Exception? error, bool perConnection) =>
        error is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted } capacity &&
        capacity.DetailCode == (perConnection
            ? SharpLinkErrorDetails.ResourceExhausted.PerConnectionCallCapacity
            : SharpLinkErrorDetails.ResourceExhausted.ServerCallCapacity) &&
        capacity.Message == (perConnection
            ? "Server call capacity is exhausted (per_connection_call_capacity)."
            : "Server call capacity is exhausted (server_call_capacity).");

    private static SharpLinkAdmissionContext CreateAdmissionContext()
        => new(1, 2, RpcMethodKind.Unary, "runtime-control-integration", null, null);

    private static async Task<Exception?> CaptureFailureAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task ObserveTerminalAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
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

    private static void AssertKernelEmpty(AdmissionStateKernel kernel, string scenario)
        => Ensure(
            kernel.LiveProgramCount == 0 && kernel.RetiredProgramCount == 0 &&
            kernel.RuleStateCount == 0 && kernel.PartitionStateCount == 0 &&
            kernel.QueuedCalls == 0 && kernel.QueuedBytes == 0 && kernel.ActivePermits == 0,
            $"{scenario}: admission lifecycle diagnostics must return to zero");

    private static void Ensure(bool condition, string scenario)
    {
        if (!condition)
            throw new Exception($"assert failed: {scenario}");
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _serverCancellation;
        private readonly Task _serverTask;
        private bool _disposed;

        private Harness(
            CancellationTokenSource serverCancellation,
            Task serverTask,
            SharpLinkServer server,
            ISharpLinkClient clientA,
            ISharpLinkClient clientB)
        {
            _serverCancellation = serverCancellation;
            _serverTask = serverTask;
            Server = server;
            ClientA = clientA;
            ClientB = clientB;
        }

        internal SharpLinkServer Server { get; }
        internal ISharpLinkClient ClientA { get; }
        internal ISharpLinkClient ClientB { get; }

        internal static async Task<Harness> CreateAsync(
            Action<SharpLinkRuntimeOptions>? serverRuntimeConfigure = null,
            Action<SharpLinkAdmissionControlOptions>? admissionConfigure = null)
        {
            var serverCancellation = new CancellationTokenSource();
            var serverBuilder = SharpLinkServerBuilder.Create()
                .UseHeartbeat(TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
            if (serverRuntimeConfigure is not null)
                serverBuilder.UseRuntime(serverRuntimeConfigure);
            if (admissionConfigure is not null)
                serverBuilder.UseAdmissionControl(admissionConfigure);
            serverBuilder.UseTcp(0, IPAddress.Loopback);
            var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
            var server = (SharpLinkServer)serverBuilder.Build();
            var serverTask = RunServerAsync(server, serverCancellation.Token);

            var clientA = SharpLinkClientBuilder.Create().DisableRequestTimeout()
                .UseHeartbeat(TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5))
                .UseTcp(IPAddress.Loopback.ToString(), port)
                .Build();
            var clientB = SharpLinkClientBuilder.Create().DisableRequestTimeout()
                .UseHeartbeat(TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5))
                .UseTcp(IPAddress.Loopback.ToString(), port)
                .Build();
            await clientA.ConnectAsync();
            await clientB.ConnectAsync();
            return new Harness(serverCancellation, serverTask, server, clientA, clientB);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                await StopClientAsync(ClientA);
                await StopClientAsync(ClientB);
            }
            finally
            {
                await _serverCancellation.CancelAsync();
                try
                {
                    await Server.StopAsync(TimeSpan.Zero);
                }
                catch (Exception exception) when (
                    exception is OperationCanceledException or IOException or ObjectDisposedException)
                {
                }
                await Task.WhenAny(_serverTask, Task.Delay(1000, CancellationToken.None));
                _serverCancellation.Dispose();
            }
        }

        private static async Task StopClientAsync(ISharpLinkClient client)
        {
            try
            {
                await client.StopAsync();
            }
            catch (Exception exception) when (
                exception is OperationCanceledException or IOException or ObjectDisposedException or SharpLinkException)
            {
            }
        }

        private static Task RunServerAsync(
            ISharpLinkServer server,
            CancellationToken cancellationToken)
            => Task.Run(async () =>
            {
                try
                {
                    await server.RunUntilStoppedAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }
            }, CancellationToken.None);
    }
}
