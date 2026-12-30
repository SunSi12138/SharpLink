namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    /// <summary>Provides the cluster-specific portion of client connection routing.</summary>
    private interface IEndpointClusterRuntime
    {
        SharpLinkClusterOptions Options { get; }
        void TrackTask(Task task, string suffix);
        bool HasInFlightConnections();
        bool TryBeginResizeRetirement(ClientConnection connection);
        int ReadyConnectionCount { get; }
        bool HasReadyConnection { get; }
        int PendingCallCount { get; }
        int ActiveCallCount { get; }
        int ActiveStreamCount { get; }
        SharpLinkEndpointSelectionPolicySnapshot GetEndpointSelectionPolicySnapshot();
        void UpdateLoadBalancing(SharpLinkLoadBalancingStrategy strategy);
        void UpdateEndpointSelector(ISharpLinkEndpointSelector selector);
        ClientConnection[] CaptureReadyConnections();
        ClientConnection[] CaptureOwnedConnections();
        SupportTopologyCapture CaptureSupportTopology(
            SharpLinkClientSupportSnapshotOptions options,
            long? failureEndpointKey);
        ValueTask ConnectAsync(CancellationToken cancellationToken, out CredentialAttempt? credential);
        void BeginStop();
        // A null result is permitted only when the Retry caller explicitly accepts a
        // policy-only denial and no candidate acquired a lease or reserved a connection.
        ClientConnection? GetReadyConnection(
            RpcMethodDescriptor? method,
            scoped Span<EndpointRetrySelectionState> retrySelection,
            AttemptOutcomeState? attemptOutcome,
            bool reserveCall = true,
            PreparedBindingSite? prepared = null,
            bool deferAdmissionDenial = false);
        bool TryGetEndpointCandidate(ClientConnection connection, out SharpLinkEndpointCandidate candidate);
        void HandleConnectionFailure(ClientConnection connection, Exception exception);
        void MarkConnectionDraining(ClientConnection connection);
        void RetireDrainingConnectionIfIdle(ClientConnection connection);
        void TryAdvancePlannedSessionRefreshRetirement(ClientConnection connection);
        void RequestSessionRefresh(
            RpcSession session,
            ProtocolV2SessionRefreshRequested request);
        ValueTask StopAsync();
        ValueTask DisposeResourcesAsync();
    }

    private static SharpLinkException CreateUnadmittedClusterException()
        => new(SharpLinkErrorCode.Unavailable, "No SharpLink endpoint connection is ready.");

    /// <summary>Keeps the endpoint exclusion mask in the logical retry loop across attempts.</summary>
    private struct EndpointRetrySelectionState
    {
        private object? _snapshot;
        private ulong _excludedMask;

        public ulong GetExcludedMask(object snapshot, int count, ulong unavailable = 0)
        {
            if (!ReferenceEquals(_snapshot, snapshot))
            {
                _snapshot = snapshot;
                _excludedMask = 0;
            }
            var availableMask = count == 64 ? ulong.MaxValue : (1UL << count) - 1;
            if (((_excludedMask | unavailable) & availableMask) == availableMask)
                _excludedMask = 0;
            return _excludedMask;
        }

        public void Exclude(object snapshot, int index)
        {
            if (!ReferenceEquals(_snapshot, snapshot))
            {
                _snapshot = snapshot;
                _excludedMask = 0;
            }
            _excludedMask |= 1UL << index;
        }
    }
}
