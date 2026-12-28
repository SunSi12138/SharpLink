namespace SharpLink.IntegrationTests;

public partial class InterceptorIntegrationTests
{
    [Test]
    public async Task ClientAndServerInterceptorsShouldObserveGeneratedContext()
    {
        var clientInterceptor = new RecordingClientInterceptor();
        var serverInterceptor = new RecordingServerInterceptor();
        await using var harness = await InterceptorHarness.CreateAsync(
            clientInterceptor: clientInterceptor,
            serverInterceptor: serverInterceptor);

        var result = await harness.Service.DescribeAsync(17);

        Ensure(result.Contains("client-interceptor", StringComparison.Ordinal), "client metadata reached service");
        Ensure(clientInterceptor.Method.IsIdempotent, "client descriptor idempotent marker");
        Ensure(clientInterceptor.StatusAfterNext == SharpLinkInvocationStatus.Succeeded, "client status after next");
        Ensure(serverInterceptor.Invocation is { RequestId: > 0 }, "server request ID");
        Ensure(serverInterceptor.Invocation?.Method.IsIdempotent == true, "server descriptor idempotent marker");
        Ensure(serverInterceptor.Invocation?.RemoteEndPoint is not null, "server peer endpoint");
        Ensure(serverInterceptor.StatusAfterNext == SharpLinkInvocationStatus.Succeeded, "server status after next");
    }

    [Test]
    public async Task ClientInterceptorShouldShortCircuitWithoutAConnection()
    {
        var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTcp(IPAddress.Loopback.ToString(), GetFreePort())
            .AddInterceptor(new ShortCircuitClientInterceptor(777))
            .Build();
        try
        {
            var service = client.CreateProxy<IInterceptorTestService>().Service;
            Ensure(await service.DescribeNumberAsync(1) == 777, "short-circuit response");
            Ensure(client.ClusterState == SharpLinkClusterState.Inactive, "short circuit should not connect");
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Test]
    public async Task RemoteContinuationRequiresPrepareAfterTransportIsReady()
    {
        var clientInterceptor = new AsyncBeforeNextBoundaryClientInterceptor();
        var serverInterceptor = new RecordingServerInterceptor();
        var retry = new CountingRetryPolicy();
        await using var harness = await InterceptorHarness.CreateAsync(
            clientInterceptor: clientInterceptor, serverInterceptor: serverInterceptor,
            retryPolicy: retry, prepare: false);

        async Task CallBeforePrepareAsync() => _ = await harness.Service.DescribeAsync(17);
        var failure = await CaptureSharpLinkException(CallBeforePrepareAsync());
        Ensure(failure.Code == SharpLinkErrorCode.Unavailable, "an unprepared remote continuation fails");
        Ensure(clientInterceptor.Observation?.ErrorCode == SharpLinkErrorCode.Unavailable,
            "client interceptor observes the failed continuation");
        Ensure(serverInterceptor.Observation is null && retry.Calls == 0,
            "unprepared work is neither admitted remotely nor retried");

        await harness.Proxy.PrepareAsync(TimeSpan.FromSeconds(5));
        Ensure((await harness.Service.DescribeAsync(17)).StartsWith("17|", StringComparison.Ordinal),
            "explicit preparation makes the same proxy callable");
        Ensure(serverInterceptor.Observation is not null, "the prepared call reached the server");
    }

    [Test]
    public async Task ServerInterceptorShouldRejectWithStructuredStatus()
    {
        await using var harness = await InterceptorHarness.CreateAsync(
            serverInterceptor: new RejectingServerInterceptor());
        var service = harness.Service;

        var exception = await CaptureSharpLinkException(service.DescribeNumberAsync(1).AsTask());
        Ensure(exception.Code == SharpLinkErrorCode.PermissionDenied, "server interceptor status");
        Ensure(exception.Message.Contains("policy", StringComparison.Ordinal), "server interceptor public message");
    }

    [Test]
    public async Task StructuredCancelledInterceptorFailuresShouldRecordCancelledStatus()
    {
        var clientInterceptor = new CancellingClientInterceptor();
        await using (var clientHarness = await InterceptorHarness.CreateAsync(
                         clientInterceptor: clientInterceptor))
        {
            var service = clientHarness.Service;
            var exception = await CaptureSharpLinkException(service.DescribeNumberAsync(1).AsTask());
            Ensure(exception.Code == SharpLinkErrorCode.Cancelled, "client structured cancellation code");
            Ensure(clientInterceptor.Observation?.Status == SharpLinkInvocationStatus.Cancelled,
                "client structured cancellation status");
            Ensure(ReferenceEquals(clientInterceptor.Observation?.Exception, exception),
                "client structured cancellation exception identity");
        }

        var serverInterceptor = new CancellingServerInterceptor();
        await using (var serverHarness = await InterceptorHarness.CreateAsync(
                         serverInterceptor: serverInterceptor))
        {
            var service = serverHarness.Service;
            var exception = await CaptureSharpLinkException(service.DescribeNumberAsync(1).AsTask());
            Ensure(exception.Code == SharpLinkErrorCode.Cancelled, "server structured cancellation code");
            Ensure(serverInterceptor.Observation?.Status == SharpLinkInvocationStatus.Cancelled,
                "server structured cancellation status");
            Ensure(serverInterceptor.Observation?.ErrorCode == SharpLinkErrorCode.Cancelled,
                "server structured cancellation context code");
        }
    }

    [Test]
    public async Task ServerInterceptorShouldObserveTerminalFailureBeforeUnwind()
    {
        var interceptor = new FailureObservingServerInterceptor();
        await using var harness = await InterceptorHarness.CreateAsync(serverInterceptor: interceptor);
        var service = harness.Service;

        var failure = await CaptureSharpLinkException(service.FailAsync().AsTask());

        Ensure(failure.Code == SharpLinkErrorCode.Internal, "mapped service failure code");
        Ensure(interceptor.StatusAtCatch == SharpLinkInvocationStatus.Failed,
            "server context status before interceptor unwind");
        Ensure(interceptor.ErrorCodeAtCatch == SharpLinkErrorCode.Internal,
            "server context code before interceptor unwind");
        Ensure(interceptor.ExceptionAtCatch is InvalidOperationException,
            "server context exception before interceptor unwind");
    }

    [Test]
    public async Task ServerStreamOpeningAndProducerFailureShouldShareTheSameRequest()
    {
        var interceptor = new RecordingServerInterceptor();
        var mapper = new StreamFailureMapper();
        await using var harness = await InterceptorHarness.CreateAsync(
            serverInterceptor: interceptor, exceptionMapper: mapper);
        var stream = harness.Service.FailStreamAsync().GetAsyncEnumerator();
        try
        {
            Ensure(await stream.MoveNextAsync() && stream.Current == 1, "intercepted stream first item");
            var failure = await CaptureSharpLinkException(stream.MoveNextAsync().AsTask());
            Ensure(failure.Code == SharpLinkErrorCode.Internal, "intercepted stream wire status");
        }
        finally
        {
            await stream.DisposeAsync();
        }
        await interceptor.Completed.WaitAsync(TimeSpan.FromSeconds(2));

        Ensure(interceptor.StatusAfterNext == SharpLinkInvocationStatus.Succeeded,
            "the stream opened successfully before the producer failed");
        Ensure(mapper.RequestId > 0 && mapper.RequestId == interceptor.Invocation?.RequestId,
            "the producer failure is mapped for the same intercepted request");
        Ensure(mapper.Failure is InvalidOperationException { Message: "secret-service-detail" },
            "the mapper receives the original producer exception");
    }

    [Test]
    public async Task ResponseServerInterceptorCanShortCircuitWithATypedResult()
    {
        var interceptor = new TrackingShortCircuitInterceptor(777);
        await using var harness = await InterceptorHarness.CreateAsync(serverInterceptor: interceptor);
        Ensure(await harness.Service.FailAsync() == 777,
            "the short circuit returns a typed result without reaching the failing service");
        Ensure(interceptor.Observation is { Status: SharpLinkInvocationStatus.Succeeded, Exception: null },
            "the short circuit completes successfully");
    }

    [Test]
    public async Task WrongClientShortCircuitTypeMustRecordFailure()
    {
        var interceptor = new TrackingShortCircuitInterceptor("not-an-int");
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: interceptor);
        var service = harness.Service;

        var failure = await CaptureException(service.DescribeNumberAsync(1).AsTask());

        Ensure(failure is InvalidCastException, "wrong short-circuit result type");
        Ensure(interceptor.Observation?.Status == SharpLinkInvocationStatus.Failed,
            "wrong short-circuit context status");
        Ensure(interceptor.Observation?.ErrorCode == SharpLinkErrorCode.Internal,
            "wrong short-circuit context code");
        Ensure(ReferenceEquals(interceptor.Observation?.Exception, failure),
            "wrong short-circuit exception identity");
    }

    [Test]
    public async Task ClientShortCircuitValidationMustCoverStreamAndOneWayShapes()
    {
        var wrongStream = new TrackingShortCircuitInterceptor("not-a-stream");
        await using (var client = CreateDisconnectedClient(wrongStream))
        {
            var stream = client.CreateProxy<IInterceptorTestService>().Service.FailStreamAsync().GetAsyncEnumerator();
            try
            {
                var failure = await CaptureException(stream.MoveNextAsync().AsTask());
                Ensure(failure is InvalidCastException, "wrong streaming short-circuit result type");
                Ensure(wrongStream.Observation?.Status == SharpLinkInvocationStatus.Failed,
                    "wrong streaming short-circuit context status");
            }
            finally
            {
                await stream.DisposeAsync();
            }
        }

        var wrongOneWay = new TrackingShortCircuitInterceptor(42);
        await using (var client = CreateDisconnectedClient(wrongOneWay))
        {
            var failure = await CaptureException(
                client.CreateProxy<IInterceptorTestService>().Service.NotifyAsync(1).AsTask());
            Ensure(failure is InvalidCastException, "non-marker OneWay short-circuit result");
            Ensure(wrongOneWay.Observation?.Status == SharpLinkInvocationStatus.Failed,
                "non-marker OneWay short-circuit context status");
        }

        var validStream = new TrackingShortCircuitInterceptor(ShortCircuitValues());
        await using (var client = CreateDisconnectedClient(validStream))
        {
            var values = new List<int>();
            await foreach (var value in client.CreateProxy<IInterceptorTestService>().Service.FailStreamAsync())
                values.Add(value);
            Ensure(values is [42], "valid streaming short circuit");
            Ensure(validStream.Observation?.Status == SharpLinkInvocationStatus.Succeeded,
                "valid streaming short-circuit context status");
            Ensure(client.ClusterState == SharpLinkClusterState.Inactive,
                "valid streaming short circuit should not connect");
        }

        var validOneWay = new TrackingShortCircuitInterceptor(default(SharpLinkNoResponse));
        await using (var client = CreateDisconnectedClient(validOneWay))
        {
            await client.CreateProxy<IInterceptorTestService>().Service.NotifyAsync(1);
            Ensure(validOneWay.Observation?.Status == SharpLinkInvocationStatus.Succeeded,
                "valid OneWay short-circuit context status");
            Ensure(client.ClusterState == SharpLinkClusterState.Inactive,
                "valid OneWay short circuit should not connect");
        }
    }

    [Test]
    public async Task ClientCanShortCircuitInputStreamsWithoutStartingProducers()
    {
        var upload = new TrackingShortCircuitInterceptor(42);
        await using (var client = CreateDisconnectedClient(upload))
        {
            var input = new ControlledClientStream(7);
            var service = client.CreateProxy<IInterceptorTestService>().Service;
            Ensure(await service.SumStreamAsync(input, CancellationToken.None) == 42,
                "local client-stream short circuit");
            Ensure(!input.MoveNextStarted.IsCompleted && client.ClusterState == SharpLinkClusterState.Inactive,
                "a local client-stream result does not connect or start the producer");
        }

        var duplex = new TrackingShortCircuitInterceptor(ShortCircuitValues());
        await using (var client = CreateDisconnectedClient(duplex))
        {
            var input = new ControlledClientStream(7);
            var service = client.CreateProxy<IInterceptorTestService>().Service;
            var result = new List<int>();
            await foreach (var value in service.FailDuplexAsync(input, CancellationToken.None))
                result.Add(value);
            Ensure(result is [42], "local duplex short circuit");
            Ensure(!input.MoveNextStarted.IsCompleted && client.ClusterState == SharpLinkClusterState.Inactive,
                "a local duplex result does not connect or start the producer");
        }
    }

    [Test]
    public async Task ClientStreamConsumerMustNotCaptureCallerSynchronizationContext()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var service = harness.Service;
        var stream = new ControlledClientStream(42);
        var context = new CountingSynchronizationContext();
        Task<int> call;
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            call = service.SumStreamAsync(stream, CancellationToken.None).AsTask();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        try
        {
            // Prepared input starts after the server accepts the request, without using the caller context.
            await stream.MoveNextStarted.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            stream.ReleaseFirstMoveNext();
        }
        Ensure(await call.WaitAsync(TimeSpan.FromSeconds(3)) == 42, "client stream sum");
        Ensure(context.PostCount == 0,
            $"framework client-stream enumeration posted {context.PostCount} continuation(s) to the caller context");
    }

    [Test]
    [NotInParallel]
    public async Task ServerInterceptorMayReturnContinuationDirectly()
    {
        InterceptorTestService.ResetDelayedCall();
        await using var harness = await InterceptorHarness.CreateAsync(
            serverInterceptor: new ReturningServerInterceptor());
        var call = harness.Service.DelayedAsync().AsTask();
        try
        {
            await InterceptorTestService.DelayedCallStarted.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(50);
            Ensure(!call.IsCompleted,
                "a directly returned Server continuation must represent downstream completion");
        }
        finally
        {
            InterceptorTestService.ReleaseDelayedCall();
        }
        Ensure(await call.WaitAsync(TimeSpan.FromSeconds(3)) == 42,
            "directly returned Server continuation response");
    }

    [Test]
    [NotInParallel]
    public async Task ClientInterceptorMayReturnContinuationDirectly()
    {
        InterceptorTestService.ResetDelayedCall();
        await using var harness = await InterceptorHarness.CreateAsync(
            clientInterceptor: new ReturningClientInterceptor());
        var call = harness.Service.DelayedAsync().AsTask();
        try
        {
            await InterceptorTestService.DelayedCallStarted.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(50);
            Ensure(!call.IsCompleted,
                "a directly returned Client continuation must represent downstream completion");
        }
        finally
        {
            InterceptorTestService.ReleaseDelayedCall();
        }
        Ensure(await call.WaitAsync(TimeSpan.FromSeconds(3)) == 42,
            "directly returned Client continuation response");
    }

    [Test]
    public async Task AsyncBeforeNextClientInterceptorShouldSuspendBeforeNext()
    {
        var interceptor = new AsyncBeforeNextBoundaryClientInterceptor();
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: interceptor);
        var service = harness.Service;

        Ensure(await service.DescribeNumberAsync(41) == 42, "async-before-next unary result");
        Ensure(interceptor.Observation?.Status == SharpLinkInvocationStatus.Succeeded,
            "async-before-next context status");
    }

    [Test]
    public async Task AsyncAfterNextClientInterceptorShouldSuspendAfterNext()
    {
        var interceptor = new AsyncAfterNextBoundaryClientInterceptor();
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: interceptor);
        var service = harness.Service;

        Ensure(await service.DescribeNumberAsync(41) == 42, "async-after-next unary result");
        Ensure(interceptor.Observation?.Status == SharpLinkInvocationStatus.Succeeded,
            "async-after-next context status");
    }

    [Test]
    public async Task AsyncBeforeAndAfterClientInterceptorShouldCoverOneWaySlowPath()
    {
        var interceptor = new AsyncBeforeAndAfterBoundaryClientInterceptor();
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: interceptor);
        var service = harness.Service;

        await service.NotifyAsync(17);

        Ensure(interceptor.Observation?.Status == SharpLinkInvocationStatus.Succeeded,
            "async one-way context status");
        Ensure(interceptor.Method.Kind == RpcMethodKind.OneWay, "async one-way descriptor shape");
    }

    [Test]
    public async Task NonNullableResponsesMustRejectNullAtEveryGeneratedBoundary()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var service = harness.Service;

        var unary = await CaptureSharpLinkException(service.RequiredNullAsync().AsTask());
        Ensure(unary.Code == SharpLinkErrorCode.Internal, "required unary null response");
        Ensure(await service.OptionalNullAsync() is null, "optional unary null response");

        var requiredStream = service.RequiredNullStreamAsync().GetAsyncEnumerator();
        try
        {
            var streamFailure = await CaptureSharpLinkException(requiredStream.MoveNextAsync().AsTask());
            Ensure(streamFailure.Code == SharpLinkErrorCode.Internal, "required stream null response");
        }
        finally
        {
            await requiredStream.DisposeAsync();
        }

        var optionalStream = service.OptionalNullStreamAsync().GetAsyncEnumerator();
        try
        {
            Ensure(await optionalStream.MoveNextAsync() && optionalStream.Current is null,
                "optional stream null response");
        }
        finally
        {
            await optionalStream.DisposeAsync();
        }

        Ensure(await service.CountOptionalStreamAsync(OptionalNullInput(), CancellationToken.None) == 1,
            "optional Client stream null request item");

        var requiredShortCircuit = new TrackingShortCircuitInterceptor(null);
        await using (var client = CreateDisconnectedClient(requiredShortCircuit))
        {
            var failure = await CaptureException(
                client.CreateProxy<IInterceptorTestService>().Service.RequiredNullAsync().AsTask());
            Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.Internal },
                "required Client short-circuit null response");
            Ensure(requiredShortCircuit.Observation?.Status == SharpLinkInvocationStatus.Failed,
                "required Client short-circuit null status");
        }

        var optionalShortCircuit = new TrackingShortCircuitInterceptor(null);
        await using (var client = CreateDisconnectedClient(optionalShortCircuit))
        {
            Ensure(await client.CreateProxy<IInterceptorTestService>().Service.OptionalNullAsync() is null,
                "optional Client short-circuit null response");
            Ensure(optionalShortCircuit.Observation?.Status == SharpLinkInvocationStatus.Succeeded,
                "optional Client short-circuit null status");
        }
    }

    [Test]
    public async Task UndefinedMappedErrorCodeMustFallBackToInternal()
    {
        await using var harness = await InterceptorHarness.CreateAsync(
            exceptionMapper: new UndefinedCodeExceptionMapper());
        var failure = await CaptureSharpLinkException(
            harness.Service.FailAsync().AsTask());

        Ensure(failure.Code == SharpLinkErrorCode.Internal,
            "undefined mapper code must use the safe Internal boundary");
    }

    [Test]
    public async Task AsyncServerInterceptorShouldOwnArgumentsUntilNextCompletes()
    {
        var interceptor = new DelayedFirstServerInterceptor();
        await using var harness = await InterceptorHarness.CreateAsync(serverInterceptor: interceptor);
        var service = harness.Service;

        var delayed = service.DescribeNumberAsync(123_456).AsTask();
        await interceptor.Entered.WaitAsync(TimeSpan.FromSeconds(3));

        var churn = new Task<int>[256];
        for (var index = 0; index < churn.Length; index++)
            churn[index] = service.DescribeNumberAsync(index).AsTask();

        interceptor.Release();
        Ensure(await delayed.WaitAsync(TimeSpan.FromSeconds(3)) == 123_457, "delayed arguments remain owned");
        var values = await Task.WhenAll(churn).WaitAsync(TimeSpan.FromSeconds(5));
        for (var index = 0; index < values.Length; index++)
            Ensure(values[index] == index + 1, $"churn response {index}");
    }

    [Test]
    public async Task CorrectContinuationUsageShouldExecuteEachTerminalOnce()
    {
        InterceptorTestService.ResetInvocationCount();
        await using (var clientHarness = await InterceptorHarness.CreateAsync(
                         clientInterceptor: new ReturningClientInterceptor()))
        {
            _ = await clientHarness.Service.CountInvocationAsync();
        }
        var clientInvocationCount = InterceptorTestService.InvocationCount;

        InterceptorTestService.ResetInvocationCount();
        await using (var serverHarness = await InterceptorHarness.CreateAsync(
                         serverInterceptor: new ReturningServerInterceptor()))
        {
            _ = await serverHarness.Service.CountInvocationAsync();
        }
        var serverInvocationCount = InterceptorTestService.InvocationCount;

        Ensure(clientInvocationCount == 1 && serverInvocationCount == 1,
            $"correct continuations execute one terminal each; client={clientInvocationCount}, server={serverInvocationCount}");
    }

    [Test]
    public async Task DefaultExceptionMapperShouldHideServiceDetails()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var service = harness.Service;

        var exception = await CaptureSharpLinkException(service.FailAsync().AsTask());
        Ensure(exception.Code == SharpLinkErrorCode.Internal, "default mapper status");
        Ensure(!exception.Message.Contains("secret-service-detail", StringComparison.Ordinal), "default mapper hides detail");

        var stream = service.FailStreamAsync().GetAsyncEnumerator();
        try
        {
            Ensure(await stream.MoveNextAsync() && stream.Current == 1, "default stream first item");
            var streamFailure = await CaptureSharpLinkException(stream.MoveNextAsync().AsTask());
            Ensure(streamFailure.Code == SharpLinkErrorCode.Internal, "default stream mapper status");
            Ensure(!streamFailure.Message.Contains("secret-service-detail", StringComparison.Ordinal),
                "default stream mapper hides detail");
        }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    [Test]
    public async Task DefaultExceptionMapperShouldPreserveStructuredServiceFailure()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var service = harness.Service;

        var unary = await CaptureSharpLinkException(service.FailMappedAsync().AsTask());
        Ensure(unary is { Code: SharpLinkErrorCode.ResourceExhausted, Message: "public-structured" },
            "the default mapper must preserve an already structured unary failure");

        var stream = service.FailMappedStreamAsync().GetAsyncEnumerator();
        try
        {
            Ensure(await stream.MoveNextAsync() && stream.Current == 1, "structured stream first item");
            var streamFailure = await CaptureSharpLinkException(stream.MoveNextAsync().AsTask());
            Ensure(streamFailure is { Code: SharpLinkErrorCode.ResourceExhausted, Message: "public-structured" },
                "the default mapper must preserve an already structured stream failure");
        }
        finally
        {
            await stream.DisposeAsync();
        }
    }

    [Test]
    public async Task ServerStreamCancellationShouldPreserveDeadlineAndCallerReason()
    {
        await using var harness = await InterceptorHarness.CreateAsync(
            requestTimeout: TimeSpan.FromMilliseconds(150));
        var service = harness.Service;

        var deadlineStream = service.WaitStreamAsync(CancellationToken.None).GetAsyncEnumerator();
        try
        {
            Ensure(await deadlineStream.MoveNextAsync() && deadlineStream.Current == 1,
                "deadline stream first item");
            var deadlineFailure = await CaptureSharpLinkException(deadlineStream.MoveNextAsync().AsTask());
            Ensure(deadlineFailure.Code == SharpLinkErrorCode.DeadlineExceeded,
                "server stream timeout must retain DeadlineExceeded");
        }
        finally
        {
            await deadlineStream.DisposeAsync();
        }

        using var cancellation = new CancellationTokenSource();
        var cancelledStream = service.WaitStreamAsync(cancellation.Token).GetAsyncEnumerator();
        try
        {
            Ensure(await cancelledStream.MoveNextAsync() && cancelledStream.Current == 1,
                "caller-cancelled stream first item");
            cancellation.Cancel();
            await EnsureOperationCancelled(cancelledStream.MoveNextAsync().AsTask());
        }
        finally
        {
            await cancelledStream.DisposeAsync();
        }

        Ensure(await service.DescribeNumberAsync(41) == 42,
            "stream cancellation terminals must leave the connection usable");
    }

    [Test]
    public async Task DetailedErrorsShouldRequireExplicitOptIn()
    {
        await using var harness = await InterceptorHarness.CreateAsync(enableDetailedErrors: true);
        var service = harness.Service;

        var exception = await CaptureSharpLinkException(service.FailAsync().AsTask());
        Ensure(exception.Code == SharpLinkErrorCode.Internal, "detailed mapper status");
        Ensure(exception.Message == "secret-service-detail", "detailed mapper message");
    }

    [Test]
    public async Task CustomExceptionMapperShouldMapUnaryAndStreamingFailures()
    {
        await using var harness = await InterceptorHarness.CreateAsync(
            exceptionMapper: new TestExceptionMapper());
        var service = harness.Service;

        var unary = await CaptureSharpLinkException(service.FailAsync().AsTask());
        Ensure(unary.Code == SharpLinkErrorCode.FailedPrecondition, "custom unary status");
        Ensure(unary.Message == "public-failure", "custom unary message");

        var clientStream = await CaptureSharpLinkException(
            service.FailClientStreamAsync(FailureInput(), CancellationToken.None).AsTask());
        Ensure(clientStream.Code == SharpLinkErrorCode.FailedPrecondition, "custom client-stream status");
        Ensure(clientStream.Message == "public-failure", "custom client-stream message");

        var stream = service.FailStreamAsync().GetAsyncEnumerator();
        try
        {
            Ensure(await stream.MoveNextAsync() && stream.Current == 1, "stream first item");
            var streamFailure = await CaptureSharpLinkException(stream.MoveNextAsync().AsTask());
            Ensure(streamFailure.Code == SharpLinkErrorCode.FailedPrecondition, "custom stream status");
            Ensure(streamFailure.Message == "public-failure", "custom stream message");
        }
        finally
        {
            await stream.DisposeAsync();
        }

        var duplex = service.FailDuplexAsync(FailureInput(), CancellationToken.None).GetAsyncEnumerator();
        try
        {
            Ensure(await duplex.MoveNextAsync() && duplex.Current == 42, "duplex first item");
            var duplexFailure = await CaptureSharpLinkException(duplex.MoveNextAsync().AsTask());
            Ensure(duplexFailure.Code == SharpLinkErrorCode.FailedPrecondition, "custom duplex status");
            Ensure(duplexFailure.Message == "public-failure", "custom duplex message");
        }
        finally
        {
            await duplex.DisposeAsync();
        }
    }

    [Test]
    public async Task ThrowingExceptionMapperShouldFallBackAndKeepConnectionUsable()
    {
        var mapper = new ThrowingExceptionMapper();
        await using var harness = await InterceptorHarness.CreateAsync(exceptionMapper: mapper);
        var service = harness.Service;

        var unary = await CaptureSharpLinkException(service.FailAsync().AsTask());
        var stream = service.FailStreamAsync().GetAsyncEnumerator();
        SharpLinkException streamFailure;
        try
        {
            Ensure(await stream.MoveNextAsync() && stream.Current == 1, "throwing mapper stream first item");
            streamFailure = await CaptureSharpLinkException(stream.MoveNextAsync().AsTask());
        }
        finally
        {
            await stream.DisposeAsync();
        }

        Ensure(unary is { Code: SharpLinkErrorCode.Internal, Message: "Internal service error." },
            "a throwing unary mapper must use the safe structured fallback");
        Ensure(streamFailure is { Code: SharpLinkErrorCode.Internal, Message: "Internal service error." },
            "a throwing stream mapper must use the same safe structured fallback");
        Ensure(mapper.CallCount == 2, "both unary and stream failures must reach the configured mapper once");
        Ensure(await service.DescribeNumberAsync(41) == 42,
            "mapper failure must not terminate or poison the owning connection");
    }

    private static async Task<SharpLinkException> CaptureSharpLinkException(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(3));
            throw new Exception("assert failed: expected SharpLinkException");
        }
        catch (SharpLinkException exception)
        {
            return exception;
        }
    }

    private static async Task EnsureOperationCancelled(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(3));
            throw new Exception("assert failed: expected OperationCanceledException");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<Exception?> CaptureException(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(3));
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static ISharpLinkClient CreateDisconnectedClient(ISharpLinkInterceptor interceptor)
        => SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTcp(IPAddress.Loopback.ToString(), GetFreePort())
            .AddInterceptor(interceptor)
            .Build();

    private static async IAsyncEnumerable<int> ShortCircuitValues()
    {
        await Task.Yield();
        yield return 42;
    }

    private static async IAsyncEnumerable<int> FailureInput()
    {
        yield return 42;
        await Task.Yield();
    }

    private static async IAsyncEnumerable<string?> OptionalNullInput()
    {
        await Task.Yield();
        yield return null;
    }

    private static void Ensure(bool condition, string name)
    {
        if (!condition)
            throw new Exception($"assert failed: {name}");
    }

    private sealed class RecordingClientInterceptor : ISharpLinkInterceptor
    {
        public RpcMethodDescriptor Method { get; private set; }
        public SharpLinkInvocationStatus StatusAfterNext { get; private set; }

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Method = context.Method;
            var observation = next.Observe();
            var metadata = new SharpLinkMetadata(
                new KeyValuePair<string, string>("source", "client-interceptor"));
            var result = await next.InvokeAsync(request, metadata);
            StatusAfterNext = observation.Status;
            return result;
        }
    }

    private sealed class AsyncBeforeNextBoundaryClientInterceptor : ISharpLinkInterceptor
    {
        public SharpLinkInvocationObservation? Observation { get; private set; }
        public RpcMethodDescriptor Method { get; private set; }

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Observation = next.Observe();
            Method = context.Method;
            await Task.Yield();
            return await next.InvokeAsync(request).ConfigureAwait(false);
        }
    }

    private sealed class AsyncAfterNextBoundaryClientInterceptor : ISharpLinkInterceptor
    {
        public SharpLinkInvocationObservation? Observation { get; private set; }

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Observation = next.Observe();
            var result = await next.InvokeAsync(request).ConfigureAwait(false);
            await Task.Yield();
            return result;
        }
    }

    private sealed class AsyncBeforeAndAfterBoundaryClientInterceptor : ISharpLinkInterceptor
    {
        public SharpLinkInvocationObservation? Observation { get; private set; }
        public RpcMethodDescriptor Method { get; private set; }

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Observation = next.Observe();
            Method = context.Method;
            await Task.Yield();
            var result = await next.InvokeAsync(request).ConfigureAwait(false);
            await Task.Yield();
            return result;
        }
    }

    private sealed class ShortCircuitClientInterceptor(int value) : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => ValueTask.FromResult((TResponse)(object)value);
    }

    private sealed class CancellingClientInterceptor : ISharpLinkInterceptor
    {
        public SharpLinkInvocationObservation? Observation { get; private set; }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Observation = next.Observe();
            return ValueTask.FromException<TResponse>(new SharpLinkException(
                SharpLinkErrorCode.Cancelled,
                "cancelled by client interceptor"));
        }
    }

    private sealed class TrackingShortCircuitInterceptor(object? value) : ISharpLinkInterceptor
    {
        public SharpLinkInvocationObservation? Observation { get; private set; }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Observation = next.Observe();
            // Deliberately cast here to exercise wrong-type failures inside a typed interceptor.
            return ValueTask.FromResult((TResponse)value!);
        }
    }

    private sealed class CountingRetryPolicy : ISharpLinkRetryPolicy
    {
        public int Calls { get; private set; }

        public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
        {
            Calls++;
            return default;
        }
    }

    private sealed class ReturningClientInterceptor : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => next.InvokeAsync(request);
    }

    private sealed class RecordingServerInterceptor : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SharpLinkUnaryCallContext? Invocation { get; private set; }
        public SharpLinkInvocationObservation? Observation { get; private set; }
        public SharpLinkInvocationStatus StatusAfterNext { get; private set; }
        public Task Completed => _completed.Task;

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Invocation = context;
            var observation = next.Observe();
            Observation = observation;
            try
            {
                var result = await next.InvokeAsync(request);
                StatusAfterNext = observation.Status;
                return result;
            }
            finally
            {
                _completed.TrySetResult();
            }
        }
    }

    private sealed class RejectingServerInterceptor : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => ValueTask.FromException<TResponse>(new SharpLinkException(
                SharpLinkErrorCode.PermissionDenied,
                "Rejected by policy."));
    }

    private sealed class CancellingServerInterceptor : ISharpLinkInterceptor
    {
        public SharpLinkInvocationObservation? Observation { get; private set; }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Observation = next.Observe();
            return ValueTask.FromException<TResponse>(new SharpLinkException(
                SharpLinkErrorCode.Cancelled,
                "cancelled by server interceptor"));
        }
    }

    private sealed class FailureObservingServerInterceptor : ISharpLinkInterceptor
    {
        public SharpLinkInvocationStatus StatusAtCatch { get; private set; }
        public SharpLinkErrorCode? ErrorCodeAtCatch { get; private set; }
        public Exception? ExceptionAtCatch { get; private set; }

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var observation = next.Observe();
            try
            {
                return await next.InvokeAsync(request).ConfigureAwait(false);
            }
            catch
            {
                StatusAtCatch = observation.Status;
                ErrorCodeAtCatch = observation.ErrorCode;
                ExceptionAtCatch = observation.Exception;
                throw;
            }
        }
    }

    private sealed class StreamFailureMapper : IRpcExceptionMapper
    {
        public long RequestId { get; private set; }
        public Exception? Failure { get; private set; }

        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        {
            RequestId = context.RequestId;
            Failure = exception;
            return new SharpLinkException(SharpLinkErrorCode.Internal, "stream failed", exception);
        }
    }

    private sealed class CountingSynchronizationContext : SynchronizationContext
    {
        private int _postCount;

        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            Interlocked.Increment(ref _postCount);
            ThreadPool.QueueUserWorkItem(
                static work =>
                {
                    var item = ((SendOrPostCallback Callback, object? State))work!;
                    item.Callback(item.State);
                },
                (callback, state));
        }
    }

    private sealed class ControlledClientStream(int value) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private readonly TaskCompletionSource<bool> _firstMoveNext =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _moveNextStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _moveNextCount;

        public Task MoveNextStarted => _moveNextStarted.Task;
        public int Current { get; private set; }

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => this;

        public ValueTask<bool> MoveNextAsync()
        {
            if (Interlocked.Increment(ref _moveNextCount) != 1)
                return ValueTask.FromResult(false);
            Current = value;
            _moveNextStarted.TrySetResult(true);
            return new ValueTask<bool>(_firstMoveNext.Task);
        }

        public void ReleaseFirstMoveNext() => _firstMoveNext.TrySetResult(true);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ReturningServerInterceptor : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => next.InvokeAsync(request);
    }

    private sealed class DelayedFirstServerInterceptor : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource<bool> _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _first;

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult(true);

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            if (Interlocked.CompareExchange(ref _first, 1, 0) == 0)
            {
                _entered.TrySetResult(true);
                await _release.Task.ConfigureAwait(false);
            }
            return await next.InvokeAsync(request).ConfigureAwait(false);
        }
    }

    private sealed class TestExceptionMapper : IRpcExceptionMapper
    {
        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
            => exception is InvalidOperationException
                ? new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "public-failure", exception)
                : new SharpLinkException(SharpLinkErrorCode.Internal, "internal", exception);
    }

    private sealed class UndefinedCodeExceptionMapper : IRpcExceptionMapper
    {
        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
            => new((SharpLinkErrorCode)int.MaxValue, "undefined", exception);
    }

    private sealed class ThrowingExceptionMapper : IRpcExceptionMapper
    {
        private int _callCount;

        internal int CallCount => Volatile.Read(ref _callCount);

        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        {
            Interlocked.Increment(ref _callCount);
            throw new InvalidOperationException("mapper failed before returning a protocol error", exception);
        }
    }
}

[RpcContract]
public interface IInterceptorTestService : IService
{
    [Idempotent]
    [NonCancellable]
    ValueTask<string> DescribeAsync(int value, SharpLinkCallContextSnapshot? callContext = null);
    [NonCancellable]
    ValueTask<int> DescribeNumberAsync(int value);
    [NonCancellable]
    ValueTask<int> FailAsync();
    [NonCancellable]
    ValueTask<int> FailMappedAsync();
    [NonCancellable]
    ValueTask<int> CountInvocationAsync();
    [NonCancellable]
    ValueTask<int> DelayedAsync();
    [NonCancellable]
    ValueTask<string> RequiredNullAsync();
    [NonCancellable]
    ValueTask<string?> OptionalNullAsync();
    [NonCancellable]
    IAsyncEnumerable<string> RequiredNullStreamAsync();
    [NonCancellable]
    IAsyncEnumerable<string?> OptionalNullStreamAsync();
    ValueTask<int> CountOptionalStreamAsync(
        IAsyncEnumerable<string?> values,
        CancellationToken cancellationToken);
    [Oneway]
    [NonCancellable]
    ValueTask NotifyAsync(int value);
    ValueTask<int> SumStreamAsync(IAsyncEnumerable<int> values, CancellationToken cancellationToken);
    ValueTask<int> FailClientStreamAsync(IAsyncEnumerable<int> values, CancellationToken cancellationToken);
    [NonCancellable]
    IAsyncEnumerable<int> FailStreamAsync();
    [NonCancellable]
    IAsyncEnumerable<int> FailMappedStreamAsync();
    [SharpLink.Sdk.Timeout(0.15)]
    IAsyncEnumerable<int> WaitStreamAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<int> FailDuplexAsync(
        IAsyncEnumerable<int> values,
        CancellationToken cancellationToken);
}

[RpcService]
public sealed class InterceptorTestService : IInterceptorTestService
{
    private static int _invocationCount;
    private static TaskCompletionSource<bool> s_delayedCallStarted = CreateGate();
    private static TaskCompletionSource<bool> s_delayedCallRelease = CreateGate();

    public static int InvocationCount => Volatile.Read(ref _invocationCount);

    public static void ResetInvocationCount() => Volatile.Write(ref _invocationCount, 0);

    public static Task DelayedCallStarted => Volatile.Read(ref s_delayedCallStarted).Task;

    public static void ResetDelayedCall()
    {
        Volatile.Write(ref s_delayedCallStarted, CreateGate());
        Volatile.Write(ref s_delayedCallRelease, CreateGate());
    }

    public static void ReleaseDelayedCall() => Volatile.Read(ref s_delayedCallRelease).TrySetResult(true);

    public static void FailDelayedCall()
        => Volatile.Read(ref s_delayedCallRelease).TrySetException(new InvalidOperationException("delayed service failure"));

    public ValueTask<string> DescribeAsync(int value, SharpLinkCallContextSnapshot? callContext = null)
    {
        var source = callContext?.Metadata is { Count: > 0 } metadata
            ? metadata[0].Value
            : "missing";
        return ValueTask.FromResult($"{value}|{source}|{callContext?.SessionId}");
    }

    public ValueTask<int> DescribeNumberAsync(int value) => ValueTask.FromResult(value + 1);

    internal Exception? UnaryFailure { get; init; }
    internal bool ReturnFaultedTask { get; init; }

    public ValueTask<int> FailAsync()
    {
        var failure = UnaryFailure ?? new InvalidOperationException("secret-service-detail");
        return ReturnFaultedTask ? ValueTask.FromException<int>(failure) : throw failure;
    }

    public ValueTask<int> FailMappedAsync()
        => throw new SharpLinkException(
            SharpLinkErrorCode.ResourceExhausted,
            "public-structured");

    public ValueTask<int> CountInvocationAsync()
        => ValueTask.FromResult(Interlocked.Increment(ref _invocationCount));

    public async ValueTask<int> DelayedAsync()
    {
        Volatile.Read(ref s_delayedCallStarted).TrySetResult(true);
        await Volatile.Read(ref s_delayedCallRelease).Task.ConfigureAwait(false);
        return 42;
    }

    public ValueTask<string> RequiredNullAsync() => ValueTask.FromResult<string>(null!);

    public ValueTask<string?> OptionalNullAsync() => ValueTask.FromResult<string?>(null);

    public async IAsyncEnumerable<string> RequiredNullStreamAsync()
    {
        await Task.Yield();
        yield return null!;
    }

    public async IAsyncEnumerable<string?> OptionalNullStreamAsync()
    {
        await Task.Yield();
        yield return null;
    }

    public async ValueTask<int> CountOptionalStreamAsync(
        IAsyncEnumerable<string?> values,
        CancellationToken cancellationToken)
    {
        var count = 0;
        await foreach (var value in values.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (value is null)
                count++;
        }
        return count;
    }

    internal Func<int, ValueTask>? NotifyHandler { get; init; }

    public ValueTask NotifyAsync(int value) => NotifyHandler?.Invoke(value) ?? ValueTask.CompletedTask;

    public async ValueTask<int> SumStreamAsync(
        IAsyncEnumerable<int> values,
        CancellationToken cancellationToken)
    {
        var sum = 0;
        await foreach (var value in values.WithCancellation(cancellationToken).ConfigureAwait(false))
            sum += value;
        return sum;
    }

    public async ValueTask<int> FailClientStreamAsync(
        IAsyncEnumerable<int> values,
        CancellationToken cancellationToken)
    {
        await foreach (var _ in values.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
        }
        throw new InvalidOperationException("secret-service-detail");
    }

    public async IAsyncEnumerable<int> FailStreamAsync()
    {
        yield return 1;
        await Task.Yield();
        throw new InvalidOperationException("secret-service-detail");
    }

    public async IAsyncEnumerable<int> FailMappedStreamAsync()
    {
        yield return 1;
        await Task.Yield();
        throw new SharpLinkException(
            SharpLinkErrorCode.ResourceExhausted,
            "public-structured");
    }

    public async IAsyncEnumerable<int> WaitStreamAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return 1;
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<int> FailDuplexAsync(
        IAsyncEnumerable<int> values,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var value in values.WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return value;
        throw new InvalidOperationException("secret-service-detail");
    }

    private static TaskCompletionSource<bool> CreateGate()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
