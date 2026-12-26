namespace SharpLink.Runtime;

internal sealed partial class StreamManager
{
    // Capture stable mailboxes before user invocation: session teardown may remove the
    // routing entries, but cannot invalidate their already-admitted physical children.
    internal InputStreamDrain CaptureInputStreamDrain(long requestId, int streamCount)
    {
        var routes = Volatile.Read(ref _dispatchersByRequestId);
        if (routes is null || !routes.TryGetValue(requestId, out var request))
            return default;
        return request.CaptureInputStreamDrain(streamCount);
    }

    internal readonly struct InputStreamDrain(
        PreAdmissionStreamDispatcher? first,
        PreAdmissionStreamDispatcher? second,
        PreAdmissionStreamDispatcher?[]? remaining)
    {
        internal bool IsEmpty => first is null && second is null && remaining is null;

        internal async ValueTask CompleteAsync()
        {
            Exception? failure = null;
            // Closing admission invokes no cleanup: even a synchronous Dispose/credit
            // callback from the first child must find every sibling's business gate closed.
            first?.CloseChildAdmission();
            second?.CloseChildAdmission();
            if (remaining is not null)
                foreach (var child in remaining)
                    child?.CloseChildAdmission();
            // Already-admitted dispatches remain counted by their stable mailbox.
            Close(first, ref failure);
            Close(second, ref failure);
            if (remaining is not null)
                foreach (var child in remaining)
                    Close(child, ref failure);
            await JoinAsync(first).ConfigureAwait(false);
            await JoinAsync(second).ConfigureAwait(false);
            if (remaining is not null)
                foreach (var child in remaining)
                    await JoinAsync(child).ConfigureAwait(false);
            if (failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        private static void Close(PreAdmissionStreamDispatcher? child, ref Exception? failure)
        {
            try { child?.CompleteClosedChildAbandon(); }
            catch (Exception exception)
            {
                failure = failure is null ? exception : new AggregateException(failure, exception);
            }
        }

        private static ValueTask JoinAsync(PreAdmissionStreamDispatcher? child)
            => child?.WaitForAbandonedChildAsync() ?? ValueTask.CompletedTask;
    }

    private sealed partial class RequestDispatchers
    {
        internal InputStreamDrain CaptureInputStreamDrain(int count)
        {
            lock (NamedRouteGate)
            {
                if (_namedRoutes is null && _secondNamedRoute is null)
                    return default;
                var first = GetNamedUnderGate(FirstInputStreamId)?.Dispatcher as PreAdmissionStreamDispatcher;
                first?.RequirePhysicalChildJoin();
                PreAdmissionStreamDispatcher? second = null;
                if (count > 1)
                {
                    second = GetNamedUnderGate(SecondInputStreamId)?.Dispatcher as PreAdmissionStreamDispatcher;
                    second?.RequirePhysicalChildJoin();
                }
                PreAdmissionStreamDispatcher?[]? remaining = null;
                if (count > 2)
                {
                    remaining = new PreAdmissionStreamDispatcher?[count - 2];
                    for (var id = 3; id <= count; id++)
                    {
                        var child = GetNamedUnderGate((ushort)id)?.Dispatcher as PreAdmissionStreamDispatcher;
                        remaining[id - 3] = child;
                        child?.RequirePhysicalChildJoin();
                    }
                }
                return new InputStreamDrain(first, second, remaining);
            }
        }
    }
}
