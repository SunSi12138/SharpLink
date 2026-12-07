

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private static readonly Func<ILogger, string, IDisposable?> SSessionScope =
        LoggerMessage.DefineScope<string>("SessionId:{SessionId}");

    private static readonly Func<ILogger, long, IDisposable?> SRequestScope =
        LoggerMessage.DefineScope<long>("RequestId:{RequestId}");


    [Conditional("DEBUG")]
    private static void DebugLogClientHeartbeatReceived(ILogger logger) => LogClientHeartbeatReceived(logger);

    private static IDisposable? BeginSessionLogScope(ILogger logger, string sessionId) => SSessionScope(logger, sessionId);

    private static IDisposable? BeginRequestLogScope(ILogger logger, long requestId) => SRequestScope(logger, requestId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static IDisposable? BeginDispatchRequestLogScope(
        ILogger logger, long requestId, bool probeAmbient, out bool ambientChanged)
    {
        // The default factory is resolved to this singleton. Its scope token is
        // non-null, but it must take the original BeginScope without probing EC.
        if (probeAmbient && !ReferenceEquals(logger, NullLogger<SharpLinkServer>.Instance))
            return BeginRequestLogScopeAndProbeAmbient(logger, requestId, out ambientChanged);

        ambientChanged = false;
        return BeginRequestLogScope(logger, requestId);
    }

    private static IDisposable? BeginRequestLogScopeAndProbeAmbient(
        ILogger logger, long requestId, out bool ambientChanged)
    {
        var before = ExecutionContext.Capture();
        var scope = BeginRequestLogScope(logger, requestId);
        // A configured factory can also return a non-null, no-op scope.
        ambientChanged = before is not null && scope is not null &&
            ExecutionContext.Capture() is { } after && !ReferenceEquals(before, after);
        return scope;
    }

    [LoggerMessage(EventId = LogEvents.Connection.ClientConnected, Level = LogLevel.Information, Message = "Client connected.")]
    private static partial void LogClientConnected(ILogger logger);

    [LoggerMessage(EventId = LogEvents.Connection.ClientDisconnected, Level = LogLevel.Information, Message = "Client disconnected.")]
    private static partial void LogClientDisconnected(ILogger logger);

    [LoggerMessage(EventId = LogEvents.Connection.HandshakeFailed, Level = LogLevel.Warning, Message = "Handshake failed for client.")]
    private static partial void LogHandshakeFailed(ILogger logger);

    [LoggerMessage(EventId = LogEvents.Connection.TlsHandshakeFailed, Level = LogLevel.Warning, Message = "TLS handshake failed for client.")]
    private static partial void LogTlsHandshakeFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = LogEvents.Transport.TlsEstablished, Level = LogLevel.Information, Message = "TLS established using {Protocol} and {CipherSuite}.")]
    private static partial void LogTlsEstablished(ILogger logger, SslProtocols protocol, TlsCipherSuite cipherSuite);

    [LoggerMessage(EventId = LogEvents.Connection.ProtocolViolation, Level = LogLevel.Warning, Message = "Client connection was closed because of a protocol violation ({Reason}).")]
    private static partial void LogProtocolViolation(ILogger logger, string reason);

    [LoggerMessage(EventId = LogEvents.Connection.ProtocolViolationSuppressed, Level = LogLevel.Warning, Message = "Client protocol violations are being rate-limited; {SuppressedCount} event(s) were suppressed.")]
    private static partial void LogProtocolViolationSuppressed(ILogger logger, int suppressedCount);

    [LoggerMessage(EventId = LogEvents.Connection.ConnectionAdmissionRejected, Level = LogLevel.Warning, Message = "Connection rejected because the {Reason} bound is exhausted.")]
    private static partial void LogConnectionAdmissionRejected(ILogger logger, string reason);

    [LoggerMessage(EventId = LogEvents.Connection.HeartbeatTimeout, Level = LogLevel.Warning, Message = "Client disconnected due to heartbeat timeout.")]
    private static partial void LogClientHeartbeatTimeout(ILogger logger);

    [LoggerMessage(EventId = LogEvents.Rpc.OneWayDispatchFailed, Level = LogLevel.Warning, Message = "One-way RPC dispatch failed.")]
    private static partial void LogOnewayRpcDispatchFailed(ILogger logger, Exception e);

    [LoggerMessage(EventId = LogEvents.Rpc.ResourceExhausted, Level = LogLevel.Warning, Message = "One-way RPC was rejected because a bounded resource is exhausted ({Reason}).")]
    private static partial void LogOnewayRpcResourceExhausted(ILogger logger, string reason);

    [LoggerMessage(EventId = LogEvents.Rpc.DispatchFailed, Level = LogLevel.Error, Message = "Unhandled exception in RPC dispatch.")]
    private static partial void LogRpcDispatchUnhandledException(ILogger logger, Exception e);

    [LoggerMessage(EventId = LogEvents.Rpc.CallAbandoned, Level = LogLevel.Debug, Message = "RPC call was abandoned with reason {Reason}; any late response is suppressed.")]
    private static partial void LogRpcCallAbandoned(ILogger logger, ServerCallCancellationReason reason);

    [LoggerMessage(EventId = LogEvents.Server.BackgroundLoopUnhandledException, Level = LogLevel.Error, Message = "Server background loop {LoopName} failed.")]
    private static partial void LogServerBackgroundLoopUnhandledException(ILogger logger, string loopName, Exception e);

    [LoggerMessage(EventId = LogEvents.Server.CallCapacityConfigured, Level = LogLevel.Information, Message = "Server call capacity configured: per_connection={MaxConcurrentCallsPerConnection}, per_server={MaxConcurrentCallsPerServer}.")]
    private static partial void LogServerCallCapacityConfigured(
        ILogger logger,
        int maxConcurrentCallsPerConnection,
        int maxConcurrentCallsPerServer);

    [LoggerMessage(EventId = LogEvents.Server.ConnectionAdmissionConfigured, Level = LogLevel.Information, Message = "Server connection admission configured: max_connections={MaxConnections}, max_handshakes={MaxHandshakes}.")]
    private static partial void LogServerConnectionAdmissionConfigured(
        ILogger logger,
        int maxConnections,
        int maxHandshakes);

    [LoggerMessage(EventId = LogEvents.Server.ForcedCallsRemaining, Level = LogLevel.Warning, Message = "Server grace period expired with {ActiveCalls} user calls still running; their service graph will be released after they finish.")]
    private static partial void LogForcedCallsRemaining(ILogger logger, int activeCalls);

    [LoggerMessage(EventId = LogEvents.Server.DeferredCleanupFailed, Level = LogLevel.Error, Message = "Deferred server cleanup {CleanupName} failed.")]
    private static partial void LogDeferredCleanupFailed(ILogger logger, string cleanupName, Exception exception);

    [LoggerMessage(EventId = LogEvents.Server.FrameworkCleanupTimeout, Level = LogLevel.Critical, Message = "Server framework cleanup exceeded its fixed {CleanupBudgetSeconds}-second budget; StopAsync is returning with the server faulted.")]
    private static partial void LogFrameworkCleanupTimeout(ILogger logger, int cleanupBudgetSeconds);

    [LoggerMessage(EventId = LogEvents.Connection.HeartbeatReceived, Level = LogLevel.Debug, Message = "Received client heartbeat.")]
    private static partial void LogClientHeartbeatReceived(ILogger logger);
}
