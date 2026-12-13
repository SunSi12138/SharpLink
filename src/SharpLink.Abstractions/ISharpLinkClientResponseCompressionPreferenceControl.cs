namespace SharpLink.Abstractions;

/// <summary>Optional publication and coordination of remote server-to-client response compression.</summary>
public interface ISharpLinkClientResponseCompressionPreferenceControl
{
    /// <summary>Publishes the desired value and waits for the current eligible Ready session cohort to converge.</summary>
    /// <remarks>
    /// Caller cancellation affects only that caller's convergence wait, not publication or session work.
    /// An empty cohort can complete synchronously. Repeating a value still reconciles eligible sessions.
    /// </remarks>
    ValueTask<SharpLinkRuntimeConfigurationUpdateResult> TrySetResponseCompressionPreferenceAsync(
        bool allowResponseCompression,
        CancellationToken cancellationToken = default);
}
