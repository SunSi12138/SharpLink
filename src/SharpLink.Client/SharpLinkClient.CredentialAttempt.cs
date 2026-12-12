namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // Each physical attempt owns its receipt. A shared initial connect publishes its
    // receipt beside the task, under the same gate, never on a caller's ambient context.
    private CredentialAttempt? BeginCredentialAttempt() => _authenticator is null ? null : new();

    // Parallel endpoint attempts must not overwrite one another. Only the failure
    // selected as the cause of the cluster exception contributes its receipt.
    private readonly record struct InitialDialResult(Exception? Failure, CredentialAttempt? Origin);

    private sealed class CredentialAttempt
    {
        private WeakReference<Exception>? _provider;

        public void Record(Exception error) => _provider = new(error);
        public void Select(CredentialAttempt? selected) => _provider = selected?._provider;

        public Exception? Match(Exception error)
        {
            if (_provider is null || !_provider.TryGetTarget(out var source))
                return null;

            // Only follow the primary failure of the framework's cleanup aggregates
            // and cluster wrappers. A normalized timeout or Stop has a different cause.
            for (Exception? current = error; current is not null; current = current.InnerException)
            {
                if (ReferenceEquals(current, source))
                    return source;
                if (current is not (AggregateException or SharpLinkException))
                    break;
            }
            return null;
        }
    }

    private static readonly Action<ILogger, string, Guid, Exception?> LogCredentialFailure =
        LoggerMessage.Define<string, Guid>(
            LogLevel.Warning,
            new EventId(LogEvents.Client.ConnectionAttemptFailed, nameof(LogClientConnectionAttemptFailed)),
            "Client credential provider failed. Type={ExceptionType}, FailureId={FailureId}.");

    private static void LogDialFailure(ILogger logger, string loopName, Exception failure, CredentialAttempt? origin)
    {
        if (origin?.Match(failure) is { } provider)
            LogCredentialFailure(logger, SupportRedaction.GetSafeExceptionType(provider), Guid.NewGuid(), null);
        else
            LogClientConnectionAttemptFailed(logger, loopName, failure);
    }
}
