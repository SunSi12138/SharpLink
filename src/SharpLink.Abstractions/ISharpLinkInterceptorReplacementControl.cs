namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional snapshot replacement of a client or server interceptor chain.</summary>
public interface ISharpLinkInterceptorReplacementControl
{
    /// <summary>Attempts to replace the interceptor snapshot for future calls.</summary>
    /// <remarks>Build and validate the complete candidate before publication. Active calls keep their captured snapshot.</remarks>
    SharpLinkRuntimeConfigurationUpdateResult TryReplaceInterceptors(
        IEnumerable<ISharpLinkInterceptor> interceptors);
}
