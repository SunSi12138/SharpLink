namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    [NotInParallel]
    public async Task QueuedClientStreamCallerCancellationShouldReleaseAdmissionAndStreamResources()
    {
        using var metrics = new LifecycleMetricProbe(
            LifecycleMetricProbe.AdmissionPermits,
            LifecycleMetricProbe.AdmissionQueuedCalls,
            LifecycleMetricProbe.ActiveStreams);
        TestService.ResetActiveUploads();
        TestService.ResetBlockingAdd();
        await using var harness = await TestHarness.CreateAsync(
            serverConfigure: builder => builder.UseAdmissionControl(options =>
            {
                options.Global.UseConcurrency(1);
                options.MaxQueuedCalls = 1;
                options.MaxQueuedBytes = 64 * 1024;
                options.MaxQueueDelay = TimeSpan.FromSeconds(10);
            }));
        var client = (SharpLinkClient)harness.Client;
        var service = await harness.PrepareServiceAsync<ITestService>();
        var connection = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single();
        var session = connection.Session;
        var inputWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<int> ControlledUpload([EnumeratorCancellation] CancellationToken token)
        {
            try
            {
                yield return 2;
                inputWaiting.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                cleanupHeld.TrySetResult();
                await releaseCleanup.Task;
            }
        }

        bool SameSession()
            => ReadCreditTestField<ClientConnection[]>(client, "_readyConnections") is [var current] &&
               ReferenceEquals(connection, current) && ReferenceEquals(session, current.Session) &&
               connection.CanAcceptCalls;

        (int Pending, int Calls, int Streams, int Producers, int AllPending, int AllCalls, int AllStreams) Counts()
            => (connection.PendingCalls.Count, connection.ActiveCallCount, session.StreamManager.ActiveStreamCount,
                connection.PendingCalls.ActiveInputProducerCount, client.PendingCallCount, client.ActiveClientCallCount,
                client.ActiveClientStreamCount);

        async Task AssertDrainedAsync(string phase)
        {
            var first = Counts();
            var last = first;
            var deadline = Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency;
            while (last != default && SameSession() && Stopwatch.GetTimestamp() < deadline)
            {
                await Task.Yield();
                last = Counts();
            }

            Ensure(SameSession() && last == default,
                $"P2-T04 {phase}: same session={SameSession()}, pending/calls/streams/producers + " +
                $"aggregate pending/calls/streams: first={first}, last={last}");
        }

        var active = service.BlockingAddAsync(1, 1, CancellationToken.None).AsTask();
        using var cancellation = new CancellationTokenSource();
        try
        {
            await TestService.WaitForBlockingAddStartedAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await metrics.WaitForValueAsync(
                LifecycleMetricProbe.AdmissionPermits, 1, "P2-T04 active permit");
            var queued = service.UploadAsync(
                ControlledUpload(cancellation.Token),
                cancellation.Token).AsTask();
            await metrics.WaitForValueAsync(
                LifecycleMetricProbe.AdmissionQueuedCalls, 1, "P2-T04 queued waiter");
            await metrics.WaitForAtLeastAsync(
                LifecycleMetricProbe.ActiveStreams, 1, "P2-T04 pre-admission stream reservation");

            await inputWaiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cancellation.CancelAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Ensure(await CaptureExceptionAsync(queued).WaitAsync(TimeSpan.FromSeconds(10)) is OperationCanceledException,
                "P2-T04 queued client stream observes caller cancellation");
            await metrics.WaitForValueAsync(
                LifecycleMetricProbe.AdmissionQueuedCalls, 0, "P2-T04 waiter release");
            await metrics.WaitForValueAsync(
                LifecycleMetricProbe.ActiveStreams, 0, "P2-T04 stream reservation release");
            var queuedReleased = ServerLifecycleResourceInspector.Capture(harness.Server);
            Ensure(queuedReleased is
            {
                AdmissionQueuedCalls: 0,
                AdmissionQueuedBytes: 0,
                AdmissionPermits: 1
            },
                "P2-T04 waiter/retained payload/stream reservation release while owner retains one permit");
            Ensure(TestService.ActiveUploads == 0,
                "P2-T04 canceled queued stream never reaches the service");

            TestService.ReleaseBlockingAdd();
            Ensure(await active.WaitAsync(TimeSpan.FromSeconds(10)) == 2,
                "P2-T04 active permit owner completes");
            await metrics.WaitForValueAsync(
                LifecycleMetricProbe.AdmissionPermits, 0, "P2-T04 permit release");
            // Logical cancellation and server permit release do not join the input iterator.
            // The original connection must charge the producer until its cleanup actually exits.
            await cleanupHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var held = Counts();
            Ensure(SameSession() && held.Producers == 1 && held.Calls >= 1,
                $"P2-T04 original input producer remains charged during iterator cleanup: {held}");
            releaseCleanup.TrySetResult();
            await AssertDrainedAsync("after iterator exit");
            Ensure(await service.AddAsync(3, 4) == 7,
                "P2-T04 released admission capacity is reusable");
            await AssertDrainedAsync("after same-session reuse");
            await StopHarnessAndAssertResourcesAsync(harness, "P2-T04");
        }
        finally
        {
            releaseCleanup.TrySetResult();
            TestService.ReleaseBlockingAdd();
            await cancellation.CancelAsync();
        }
    }
}
