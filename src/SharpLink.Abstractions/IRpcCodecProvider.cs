namespace SharpLink.Abstractions;

/// <summary>Resolves codecs without relying on process-wide mutable configuration.</summary>
public interface IRpcCodecProvider
{
    /// <summary>Gets the codec registered for <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The value type to encode or decode.</typeparam>
    /// <returns>The codec bound to this runtime context.</returns>
    IRpcCodec<T> GetCodec<T>();
}
