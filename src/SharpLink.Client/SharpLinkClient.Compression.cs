namespace SharpLink.Client;

internal sealed partial class SharpLinkClient :
    ISharpLinkClientRequestCompressionControl,
    ISharpLinkClientResponseCompressionPreferenceControl
{
    private readonly CompressionSendPolicyState _requestCompressionPolicy;
    private ResponseCompressionPreferenceSnapshot _responseCompressionPreference =
        ResponseCompressionPreferenceSnapshot.InitialAllowed;
    internal Action? BeforeResponseCompressionReadyReconciliationTestHook { get; set; }

    public void UpdateRequestCompressionPolicy(SharpLinkCompressionSendPolicy policy)
    {
        var result = TryUpdateRequestCompressionPolicyCore(policy);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message ?? "Request compression policy publication was rejected.");
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientRequestCompressionControl.TryUpdateRequestCompressionPolicy(
        SharpLinkCompressionSendPolicy policy)
        => TryUpdateRequestCompressionPolicyCore(policy);

    public ValueTask SetResponseCompressionPreferenceAsync(
        bool allowResponseCompression,
        CancellationToken cancellationToken = default)
    {
        var result = TryPublishResponseCompressionPreference(allowResponseCompression, out var desired);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message ?? "Response compression preference publication was rejected.");
        return ReconcilePublishedResponseCompressionPreferenceAsync(desired, cancellationToken);
    }

    async ValueTask<SharpLinkRuntimeConfigurationUpdateResult>
        ISharpLinkClientResponseCompressionPreferenceControl.TrySetResponseCompressionPreferenceAsync(
            bool allowResponseCompression,
            CancellationToken cancellationToken)
    {
        var result = TryPublishResponseCompressionPreference(allowResponseCompression, out var desired);
        if (result.Succeeded)
            await ReconcilePublishedResponseCompressionPreferenceAsync(desired, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private ValueTask ReconcilePublishedResponseCompressionPreferenceAsync(
        ResponseCompressionPreferenceSnapshot desired,
        CancellationToken cancellationToken)
        => ApplyResponseCompressionPreferenceToCohortAsync(
            CaptureResponseCompressionPreferenceCohort(), desired, cancellationToken);

    internal static async ValueTask ApplyResponseCompressionPreferenceToCohortAsync(
        RpcSession[] cohort,
        ResponseCompressionPreferenceSnapshot desired,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cohort);
        List<Exception>? failures = null;
        var failed = cohort.Length == 0 ? Array.Empty<bool>() : new bool[cohort.Length];

        for (var index = 0; index < cohort.Length; index++)
        {
            try
            {
                cohort[index].ReconcileResponseCompressionPreference(desired);
            }
            catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.ConnectionClosed)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception exception)
            {
                failed[index] = true;
                (failures ??= []).Add(exception);
            }
        }

        for (var index = 0; index < cohort.Length; index++)
        {
            if (failed[index])
                continue;
            try
            {
                await cohort[index].WaitForResponseCompressionPreferenceAsync(
                    desired.Generation,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.ConnectionClosed)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        ThrowResponseCompressionPreferenceFailures(failures);
    }

    private ResponseCompressionPreferenceSnapshot CaptureResponseCompressionPreference()
        => Volatile.Read(ref _responseCompressionPreference);

    private void ReconcileResponseCompressionPreferenceAfterReadyPublication(RpcSession session)
    {
        // Every topology funnels ready publication through this method. Attach the refresh
        // owner here so the session-level parser can stay topology-agnostic while a refresh
        // received after bootstrap is routed back to the exact physical connection.
        session.SessionRefreshRequested += request => HandleSessionRefreshRequest(session, request);

        BeforeResponseCompressionReadyReconciliationTestHook?.Invoke();
        if (!session.HasNegotiatedCompression)
            return;
        session.ReconcileResponseCompressionPreference(CaptureResponseCompressionPreference());
    }

    private static void ThrowResponseCompressionPreferenceFailures(List<Exception>? failures)
    {
        if (failures is null || failures.Count == 0)
            return;
        if (failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        throw new AggregateException("One or more response-compression preference sessions failed to converge.", failures);
    }

    private SharpLinkRuntimeConfigurationUpdateResult TryPublishResponseCompressionPreference(
        bool allowed,
        out ResponseCompressionPreferenceSnapshot desired)
    {
        lock (_stateGate)
        {
            var state = DialPhase;
            desired = Volatile.Read(ref _responseCompressionPreference);
            if (IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Client state '{state}' does not accept response compression preference updates.");

            if (desired.Allowed != allowed)
            {
                if (desired.Generation == ulong.MaxValue)
                    throw new InvalidOperationException("The response compression preference generation is exhausted.");
                desired = new ResponseCompressionPreferenceSnapshot(desired.Generation + 1, allowed);
                Volatile.Write(ref _responseCompressionPreference, desired);
            }

            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }

    private RpcSession[] CaptureResponseCompressionPreferenceCohort()
    {
        var ready = _cluster is null
            ? Volatile.Read(ref _readyConnections)
            : _cluster.CaptureReadyConnections();
        if (ready.Length == 0)
            return [];

        var eligible = new List<RpcSession>(ready.Length);
        for (var index = 0; index < ready.Length; index++)
        {
            var connection = ready[index];
            if (connection.CanAcceptCalls && connection.Session.HasNegotiatedCompression)
                eligible.Add(connection.Session);
        }
        return eligible.Count == 0 ? [] : eligible.ToArray();
    }
}
