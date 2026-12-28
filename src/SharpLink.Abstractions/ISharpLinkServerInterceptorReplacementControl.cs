namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional snapshot replacement of the original runtime server interceptor chain.</summary>
public interface ISharpLinkServerInterceptorReplacementControl
{
    /// <summary>Attempts to replace the interceptor snapshot for future calls.</summary>
    /// <remarks>Build and validate the complete candidate before publication; active calls keep their captured snapshot.</remarks>
    SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptors(
        IEnumerable<ISharpLinkInterceptor> interceptors);
}
