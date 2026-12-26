using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private ValueTask InvokeServiceAsync(
        ServerConnectionState connection,
        RpcSession session,
        PreparedMethodFacts facts,
        ServerPreparedBindings.Use binding,
        ServerCallCancellationState? callState,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot? context,
        RpcDeadline deadline = default, SharpLinkMetadata? metadata = null)
        => InvokeServiceWithResponseHandoffAsync(connection, session, facts, binding, callState, requestId,
            arguments, output, cancellationToken, context, out _, allowResponseHandoff: false, deadline, metadata);

    private ValueTask InvokeServiceWithResponseHandoffAsync(
        ServerConnectionState connection,
        RpcSession session,
        in PreparedMethodFacts facts,
        ServerPreparedBindings.Use binding,
        ServerCallCancellationState? callState,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot? context,
        out ServiceInvocationHandoff handoff,
        bool allowResponseHandoff,
        RpcDeadline deadline = default, SharpLinkMetadata? metadata = null,
        bool allowScopedContinuation = false, bool allowRuntimeScopedContinuation = false)
    {
        handoff = default;
        var methodDescriptor = facts.Descriptor;
        var authentication = context is null ? connection.AuthenticationContext : context.Authentication;
        if (authentication?.IsExpired() == true)
        {
            // A valid connection can outlive its credential. A request already
            // expired here must not resolve a service factory or create a scope.
            var error = CreateExpiredAuthenticationError();
            var rejectedTelemetry = StartServerTelemetryCall(
                methodDescriptor, requestId, binding.GetMetricIdentity(facts.ExecutorSlot));
            rejectedTelemetry.Complete(error);
            return ValueTask.FromException(error);
        }

        var oneWayInput = methodDescriptor.Kind == RpcMethodKind.OneWay && methodDescriptor.HasClientStreams;
        var isStream = oneWayInput || methodDescriptor.Kind is RpcMethodKind.ClientStreaming or
            RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
        if (!binding.TryEnterExecution(isStream, out var registration, out var executionLease))
        {
            var error = PreparedBindingRetiredError();
            var rejectedTelemetry = StartServerTelemetryCall(
                methodDescriptor, requestId, binding.GetMetricIdentity(facts.ExecutorSlot));
            rejectedTelemetry.Complete(error);
            return ValueTask.FromException(error);
        }
        if (executionLease.IsAcquired)
        {
            if (callState is null)
            {
                executionLease.Dispose();
                throw new InvalidOperationException("A dynamic call needs a physical owner.");
            }
            callState.AttachExecutionLease(executionLease);
        }

        var typed = CaptureTypedExecutor(in facts, registration, out var execute);
        var isStaticSingleton = registration.TryGetStaticSingleton(
            connection.GeneratedBridge, requestId, out var singleton, context);
        // Only a prepared static Unary may omit its snapshot. With no context consumer
        // or observers, pass the original deadline directly to the selected executor.
        // The caller still owns every completion schedule, including synchronous throws.
        if (isStaticSingleton && context is null && facts.CanOmitCallContext && !facts.UsesCallContextValue &&
            typed is null && authentication is null && !SharpLinkTelemetry.ServerCallsEnabled)
        {
            var entry = deadline.HasValue ? new RpcGeneratedEntryDeadline(deadline, _runtimeContext.TimeProvider) : default;
            return execute(singleton, connection.GeneratedBridge, in methodDescriptor, requestId, arguments,
                output, cancellationToken, in entry);
        }

        var invocationMethod = new InvocationMethod(
            methodDescriptor, registration.GetPreparedMethodMetricIdentity(facts.ExecutorSlot), typed);
        if (isStaticSingleton)
            return InvokeServiceTrackedAsync(execute, singleton, session, connection.GeneratedBridge,
                requestId, arguments, output, cancellationToken, context, invocationMethod, out handoff.DeferredMetrics,
                out handoff.SynchronousFailure,
                allowResponseHandoff && output is not null && methodDescriptor.Kind == RpcMethodKind.Unary &&
                    context is not SharpLinkServerInvocationContext,
                context is not null ? default : facts.UsesCallContextValue || invocationMethod.TypedInterceptors is not null
                    ? new RpcGeneratedEntryDeadline(new SharpLinkCallContextValue(session.Id, authentication,
                        metadata, deadline, _runtimeContext.TimeProvider))
                    : new RpcGeneratedEntryDeadline(deadline, _runtimeContext.TimeProvider));

        ArgumentNullException.ThrowIfNull(context);
        // Two-way typed inputs are finished at the invocation boundary for both
        // static and dynamic services. OneWay retains its existing physical join.
        var hasRequestStreams = registration.HasModule && oneWayInput;
        var inputDrain = registration.HasModule && oneWayInput
            ? session.StreamManager.CaptureInputStreamDrain(requestId, methodDescriptor.ClientStreamCount)
            : default;

        var invocationTracked = false;
        try
        {
            if (registration.TryGetAdmittedDynamicSingleton(
                    connection.GeneratedBridge,
                    requestId,
                    out var dynamicSingleton, context))
            {
                invocationTracked = true;
                var invocation = InvokeServiceTrackedAsync(
                    execute,
                    dynamicSingleton,
                    session,
                    connection.GeneratedBridge,
                    requestId,
                    arguments,
                    output,
                    cancellationToken,
                    context,
                    invocationMethod, out _, out _);
                if (!inputDrain.IsEmpty)
                    return CompleteDynamicOneWayInputAsync(invocation, default, inputDrain);
                return hasRequestStreams ? CompleteDynamicInputAsync(invocation, session, requestId) : invocation;
            }
        }
        catch (Exception exception)
        {
            // Acquisition has no scope. Once entered, the tracked invocation completes
            // its own scope even for a synchronous fault. Both paths still drain input.
            if (!invocationTracked)
            {
                var failedTelemetry = StartServerTelemetryCall(methodDescriptor, requestId, invocationMethod.MetricIdentity);
                failedTelemetry.Complete(exception);
            }
            var failed = ValueTask.FromException(exception);
            if (!inputDrain.IsEmpty)
                return CompleteDynamicOneWayInputAsync(failed, default, inputDrain);
            return hasRequestStreams ? CompleteDynamicInputAsync(failed, session, requestId) : failed;
        }

        ValueTask<ServiceLease> acquisition;
        try
        {
            acquisition = registration.AcquireAdmittedServiceAsync(
                connection,
                connection.GeneratedBridge,
                requestId,
                moduleLease: default, callContext: context); // Owned by the call, not by the service activation.
        }
        catch (Exception exception)
        {
            var failedTelemetry = StartServerTelemetryCall(methodDescriptor, requestId, invocationMethod.MetricIdentity);
            failedTelemetry.Complete(exception);
            throw;
        }

        if (!acquisition.IsCompletedSuccessfully)
        {
            if (!acquisition.IsCompleted && methodDescriptor.HasClientStreams && !oneWayInput)
            {
                try
                {
                    ReservePreInvocationRequestStreams(connection, methodDescriptor.ClientStreamCount,
                        requestId, cancellationToken);
                }
                catch (Exception exception)
                {
                    // Acquisition is already live. Keep the original execution owner until
                    // it has either failed or handed back the unused service lease.
                    return DisposeUnusedAcquisitionAsync(acquisition, exception);
                }
            }
            return InvokeServiceAfterAcquisitionAsync(
                acquisition,
                execute,
                session,
                connection.GeneratedBridge,
                requestId,
                arguments,
                output,
                cancellationToken,
                context,
                hasRequestStreams,
                invocationMethod,
                inputDrain);
        }

        var lease = acquisition.Result;
        if ((allowScopedContinuation || allowRuntimeScopedContinuation) &&
            registration.Lifetime == SharpLinkServiceLifetime.Call && lease.RequiresDisposal &&
            !hasRequestStreams && inputDrain.IsEmpty && !ExecutionContext.IsFlowSuppressed() &&
            !registration.ContractType.IsCollectible && !lease.Service.GetType().IsCollectible)
        {
            var runtimeScope = registration.HasModule;
            if (runtimeScope
                ? allowRuntimeScopedContinuation && invocationMethod.TypedInterceptors is null &&
                  callState is not null && executionLease.IsAcquired &&
                  registration.Module is { Assembly.IsCollectible: false }
                : allowScopedContinuation)
            {
                var started = StartScopedCallWithLeaseAsync(execute, lease, session, connection.GeneratedBridge,
                    requestId, arguments, output, cancellationToken, context, invocationMethod).GetAwaiter().GetResult();
                handoff.DeferredServiceScope = started.Scope;
                var hasScopeTail = started.Scope.Context is not null || !started.Invocation.IsCompleted;
                handoff.HasStaticCallScope = !runtimeScope && hasScopeTail;
                handoff.HasRuntimeCallScope = runtimeScope && hasScopeTail;
                return started.Invocation;
            }
        }

        return InvokeAcquiredServiceAsync(
            execute,
            lease,
            session,
            connection.GeneratedBridge,
            requestId,
            arguments,
            output,
            cancellationToken,
            context,
            hasRequestStreams,
            invocationMethod,
            inputDrain);
    }

    private static async ValueTask CompleteDynamicInputAsync(
        ValueTask invocation,
        RpcSession session,
        long requestId)
    {
        Exception? terminalException = null;
        try
        {
            await invocation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = exception;
        }

        try
        {
            await CompleteDynamicRequestStreamsAsync(session, requestId, hasRequestStreams: true)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = CombineTerminalExceptions(terminalException, exception);
        }

        if (terminalException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(terminalException).Throw();
    }

    private async ValueTask InvokeServiceAfterAcquisitionAsync(
        ValueTask<ServiceLease> acquisition,
        RpcGeneratedMethodExecutor execute,
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot context,
        bool hasRequestStreams,
        InvocationMethod method,
        StreamManager.InputStreamDrain inputDrain)
    {
        ServiceLease lease;
        try
        {
            lease = await acquisition.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var failedTelemetry = StartServerTelemetryCall(method.Descriptor, requestId, method.MetricIdentity);
            failedTelemetry.Complete(exception);
            throw;
        }

        await InvokeAcquiredServiceAsync(
            execute,
            lease,
            session,
            generatedBridge,
            requestId,
            arguments,
            output,
            cancellationToken,
            context,
            hasRequestStreams,
            method,
            inputDrain).ConfigureAwait(false);
    }

    private ValueTask InvokeServiceTrackedAsync(
        RpcGeneratedMethodExecutor execute,
        object service,
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot? context,
        InvocationMethod method,
        out SharpLinkTelemetry.CallScope deferredMetrics,
        out Exception? synchronousFailure,
        bool allowResponseHandoff = false,
        in RpcGeneratedEntryDeadline entryDeadline = default)
    {
        deferredMetrics = default;
        synchronousFailure = null;
        var methodDescriptor = method.Descriptor;
        var telemetry = StartServerTelemetryCall(method.Descriptor, requestId, method.MetricIdentity);
        // A metrics-only scope can follow the failure to the response owner.
        // An Activity must still stop here, in the context that started it.
        var deferMetricFailure = allowResponseHandoff && telemetry.IsEnabled && !telemetry.HasActivity;
        if (deferMetricFailure)
            deferredMetrics = telemetry;
        try
        {
            var inputOwner = methodDescriptor.Kind is RpcMethodKind.ClientStreaming or RpcMethodKind.DuplexStreaming
                ? (ServerGeneratedBridge)generatedBridge
                : null;
            ValueTask invocation;
            try
            {
                var invocationEntry = context is null
                    ? entryDeadline.WithTypedInterceptors(method.TypedInterceptors)
                    : new RpcGeneratedEntryDeadline(context, method.TypedInterceptors);
                invocation = InvokeServiceCoreAsync(execute, service, session, generatedBridge,
                    requestId, arguments, output, cancellationToken, context, methodDescriptor, in invocationEntry);
            }
            catch (Exception exception) when (inputOwner is not null)
            {
                invocation = ValueTask.FromException(exception);
            }
            if (inputOwner is not null)
                invocation = FinishGeneratedInputInvocationAsync(invocation, inputOwner, requestId);
            if (!telemetry.IsEnabled)
                return invocation;
            if (invocation.IsCompletedSuccessfully)
            {
                deferredMetrics = default;
                telemetry.Complete();
                return invocation;
            }
            if (invocation.IsCompleted)
            {
                if (deferMetricFailure)
                    return invocation;
                // The telemetry catch owns this failure. A source-backed ValueTask
                // cannot be converted to Task here and then returned for a second read.
                invocation.GetAwaiter().GetResult();
                deferredMetrics = default;
                telemetry.Complete();
                return ValueTask.CompletedTask;
            }
            // The static payload owner observes GetResult and closes telemetry before response
            // arbitration. Only the original, unmodified ambient can carry a sampled Activity.
            // A custom clock can run user code before the response owner captures that ambient.
            if (allowResponseHandoff &&
                (!telemetry.HasActivity ||
                    (context is null && method.TypedInterceptors is null && telemetry.HasCurrentFullActivity &&
                        ReferenceEquals(_runtimeContext.TimeProvider, TimeProvider.System) &&
                        !invocation.IsCompleted && !ExecutionContext.IsFlowSuppressed())))
            {
                deferredMetrics = telemetry;
                return invocation;
            }
            deferredMetrics = default;
            return ObserveServerCallAsync(invocation, telemetry);
        }
        catch (Exception exception)
        {
            if (!deferMetricFailure)
                telemetry.CompleteSynchronousServerFailure(exception);
            if (!allowResponseHandoff)
                throw;

            // Static Unary payload dispatch owns the synchronous failure directly.
            // Keep the original exception without a faulted receipt or a rethrow.
            synchronousFailure = exception;
            return default;
        }
    }

    private async ValueTask InvokeServiceWithLeaseAsync(
        RpcGeneratedMethodExecutor execute,
        ServiceLease lease,
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot context,
        bool hasRequestStreams,
        InvocationMethod method)
    {
        Exception? terminalException = null;
        try
        {
            await InvokeServiceTrackedAsync(
                execute,
                lease.Service,
                session,
                generatedBridge,
                requestId,
                arguments,
                output,
                cancellationToken,
                context,
                method, out _, out _).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = exception;
        }

        try
        {
            await CompleteDynamicRequestStreamsAsync(session, requestId, hasRequestStreams)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = CombineTerminalExceptions(terminalException, exception);
        }

        try
        {
            await lease.DisposeForAwaitingCallAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = CombineTerminalExceptions(terminalException, exception);
        }

        if (terminalException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(terminalException).Throw();
    }

    private static Exception CombineTerminalExceptions(Exception? first, Exception next)
        => first is null ? next : new AggregateException(first, next);

    private static ValueTask CompleteDynamicRequestStreamsAsync(
        RpcSession session,
        long requestId,
        bool hasRequestStreams)
    {
        if (hasRequestStreams && session.StreamManager is StreamManager manager)
        {
            return manager.CompleteRequestStreamsAfterDispatchesAsync(
                requestId,
                new OperationCanceledException(
                    "The RPC handler completed before its request streams drained."));
        }
        return ValueTask.CompletedTask;
    }

    private ValueTask InvokeServiceCoreAsync(
        RpcGeneratedMethodExecutor execute,
        object service,
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot? context,
        in RpcMethodDescriptor method,
        in RpcGeneratedEntryDeadline entryDeadline)
    {
        // The credential can also expire while service acquisition awaits.
        if ((context is null ? entryDeadline.Authentication : context.Authentication)?.IsExpired() == true)
            return ValueTask.FromException(CreateExpiredAuthenticationError());
        var interceptors = (context as SharpLinkServerInvocationContext)?.InterceptorGeneration as ServerInterceptorGeneration;
        if (interceptors is null || interceptors.Count == 0)
        {
            return execute(service, generatedBridge, in method, requestId, arguments, output, cancellationToken, in entryDeadline);
        }

        var launch = StartInterceptedWithOwnedArguments(
            interceptors,
            execute,
            service,
            session,
            generatedBridge,
            requestId,
            arguments,
            output,
            cancellationToken,
            (SharpLinkServerInvocationContext)context!,
            entryDeadline.TypedInterceptors);

        // Validation and copying can fail before there is an invocation to observe.
        return launch.IsCompletedSuccessfully ? launch.Result : new ValueTask(launch.AsTask());
    }

    private static SharpLinkException CreateExpiredAuthenticationError()
        => new(SharpLinkErrorCode.AuthenticationExpired, "Authentication token has expired.");

    // Keep the original synchronous ExecutionContext boundary without capturing dispatch inputs in the pending tail.
#pragma warning disable CS1998 // This launch must finish synchronously.
    private async ValueTask<ValueTask> StartInterceptedWithOwnedArguments(
        ServerInterceptorGeneration interceptors,
        RpcGeneratedMethodExecutor execute,
        object service,
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkServerInvocationContext context, RpcGeneratedUnaryInterceptors? typedInterceptors)
    {
        var length = checked((int)arguments.Length);
        var maxArgumentsBytes = session.NegotiatedMaxFramePayloadBytes;
        if (length > maxArgumentsBytes)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"RPC arguments exceed the negotiated {maxArgumentsBytes}-byte frame limit.");
        }

        byte[]? rented = null;
        try
        {
            var ownedArguments = ReadOnlySequence<byte>.Empty;
            if (length != 0)
            {
                rented = ArrayPool<byte>.Shared.Rent(length);
                arguments.CopyTo(rented);
                ownedArguments = new ReadOnlySequence<byte>(rented.AsMemory(0, length));
            }

            var invocation = InvokeComposedServerInterceptorsAsync(
                interceptors,
                execute,
                service,
                generatedBridge,
                requestId,
                ownedArguments,
                output,
                cancellationToken,
                context,
                typedInterceptors);

            if (invocation.IsCompletedSuccessfully)
            {
                invocation.GetAwaiter().GetResult();
                return default;
            }

            // The tail now owns both the observation and the buffer, even if it finished during handoff.
            var tail = CompleteInterceptedArgumentsAsync(invocation, rented);
            rented = null;
            return tail;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }
#pragma warning restore CS1998

    private static async ValueTask CompleteInterceptedArgumentsAsync(ValueTask invocation, byte[]? rented)
    {
        try
        {
            await invocation.ConfigureAwait(false);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    // The launcher consumes success inline; all other results have a single, unpooled observing tail.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask InvokeComposedServerInterceptorsAsync(
        ServerInterceptorGeneration interceptors,
        RpcGeneratedMethodExecutor execute,
        object service,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkServerInvocationContext context, RpcGeneratedUnaryInterceptors? typedInterceptors)
    {
        var timeProvider = _runtimeContext.TimeProvider;
        context.InterceptorExecutor = execute;
        context.InterceptorTypedInterceptors = typedInterceptors;
        context.InterceptorService = service;
        context.InterceptorGeneratedBridge = generatedBridge;
        context.InterceptorArguments = arguments;
        context.InterceptorOutput = output;
        context.InterceptorTimeProvider = timeProvider;
        context.InterceptorStarted = timeProvider.GetTimestamp();
        context.InterceptorTerminalReached = false;

        try
        {
            await interceptors.Entry(context).ConfigureAwait(false);
            if (output is not null && !context.InterceptorTerminalReached)
            {
                throw new InvalidOperationException(
                    "A Server interceptor must invoke its continuation for a response-bearing RPC.");
            }
            if (context.Status == SharpLinkInvocationStatus.Pending)
                context.Status = SharpLinkInvocationStatus.Succeeded;
        }
        catch (Exception exception)
        {
            RecordInvocationFailure(context, exception);
            throw;
        }
        finally
        {
            context.Elapsed = timeProvider.GetElapsedTime(context.InterceptorStarted);
            context.InterceptorExecutor = null;
            context.InterceptorTypedInterceptors = null;
            context.InterceptorService = null;
            context.InterceptorGeneratedBridge = null;
            context.InterceptorArguments = default;
            context.InterceptorOutput = null;
            context.InterceptorTimeProvider = null;
        }
    }

    // The old observer had its own async ExecutionContext boundary. Keep that isolation
    // when completing a transferred scope: synchronous application Meter callbacks must
    // not change the context used by response dispatch or exception mapping.
    internal static void CompleteDeferredServerMetrics(ref SharpLinkTelemetry.CallScope telemetry, Exception? exception = null)
    {
        if (!telemetry.IsEnabled)
            return;
        var scope = telemetry;
        telemetry = default;
        CompleteDeferredServerMetricsInContext(scope, exception).GetAwaiter().GetResult();
    }

#pragma warning disable CS1998 // Synchronous async entry restores ExecutionContext on exit.
    private static async ValueTask CompleteDeferredServerMetricsInContext(
        SharpLinkTelemetry.CallScope telemetry, Exception? exception)
        => telemetry.Complete(exception);
#pragma warning restore CS1998

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask ObserveServerCallAsync(
        ValueTask invocation,
        SharpLinkTelemetry.CallScope telemetry)
    {
        try
        {
            await invocation.ConfigureAwait(false);
            telemetry.Complete();
        }
        catch (Exception exception)
        {
            telemetry.Complete(exception);
            throw;
        }
    }

    private SharpLinkException MapServiceException(
        Exception exception,
        SharpLinkCallContextSnapshot? callContext,
        ServerConnectionState connection,
        RpcDeadline deadline,
        SharpLinkMetadata? metadata,
        RpcSession session,
        RpcMethodDescriptor method,
        long requestId,
        CancellationToken cancellationToken)
    {
        if (callContext is null && _exceptionMapper is DefaultRpcExceptionMapper defaultMapper)
        {
            // Even the default mapper can enter application code through Exception.Message.
            try { return defaultMapper.MapWithoutContext(exception); }
            catch (Exception mapperException) { return MappingFailure(exception, mapperException); }
        }

        return MapServiceException(
            exception,
            callContext ?? connection.GetCallContextSnapshot(deadline, metadata),
            session,
            method,
            requestId,
            cancellationToken);
    }

    private SharpLinkException MapServiceException(
        Exception exception,
        SharpLinkCallContextSnapshot callContext,
        RpcSession session,
        RpcMethodDescriptor method,
        long requestId,
        CancellationToken cancellationToken)
    {
        var invocationContext = callContext as SharpLinkServerInvocationContext ??
            CreateServerInvocationContext(
                session,
                method,
                requestId,
                callContext.Authentication,
                callContext.LocalRpcDeadline,
                callContext.DeadlineTimeProvider ?? _runtimeContext.TimeProvider,
                callContext.Metadata,
                cancellationToken);
        return MapServiceException(exception, invocationContext);
    }

    private SharpLinkException MapServiceException(
        Exception exception,
        SharpLinkServerInvocationContext context)
    {
        RecordInvocationFailure(context, exception);
        try
        {
            var mapped = _exceptionMapper.Map(exception, context)
                ?? throw new InvalidOperationException("The RPC exception mapper returned null.");
            context.ErrorCode = mapped.Code;
            return mapped;
        }
        catch (Exception mapperException)
        {
            context.ErrorCode = SharpLinkErrorCode.Internal;
            return MappingFailure(exception, mapperException);
        }
    }

    private SharpLinkException MappingFailure(Exception exception, Exception mapperException)
    {
        LogRpcDispatchUnhandledException(_logger, mapperException);
        return new SharpLinkException(SharpLinkErrorCode.Internal, "Internal service error.", exception);
    }

    internal SharpLinkException MapStreamServiceException(
        StripedLongMap<ServerCallCancellationState> callCancellations,
        RpcSession session,
        long requestId,
        RpcMethodDescriptor method,
        Exception exception, SharpLinkCallContextSnapshot? callContext)
    {
        if (exception is OperationCanceledException && callCancellations.TryCapture(
                requestId,
                static (capturedRequestId, state) => state.CaptureLease(capturedRequestId),
                out var callLease) &&
            callLease.TryAcquire())
        {
            try
            {
                exception = MapServerCancellationException(callLease.State, callLease.State.Deadline);
            }
            finally
            {
                callLease.ReleaseUse();
            }
        }

        if (callContext is SharpLinkServerInvocationContext context)
            return MapServiceException(exception, context);
        if (callContext is not null)
        {
            return MapServiceException(
                exception,
                callContext,
                session,
                method,
                requestId,
                CancellationToken.None);
        }
        return exception as SharpLinkException ?? new SharpLinkException(
            SharpLinkErrorCode.Internal,
            "Internal stream error.",
            exception);
    }

    private static bool IsCancellationException(Exception exception)
        => exception is OperationCanceledException or
           SharpLinkException { Code: SharpLinkErrorCode.Cancelled };

    private static void RecordInvocationFailure(
        SharpLinkServerInvocationContext context,
        Exception exception)
    {
        var cancelled = IsCancellationException(exception);
        context.Status = cancelled
            ? SharpLinkInvocationStatus.Cancelled
            : SharpLinkInvocationStatus.Failed;
        context.ErrorCode = cancelled
            ? SharpLinkErrorCode.Cancelled
            : exception is SharpLinkException sharpLinkException
                ? sharpLinkException.Code
                : SharpLinkErrorCode.Internal;
        context.Exception = exception;
    }
}
