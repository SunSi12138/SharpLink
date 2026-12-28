namespace SharpLink.Abstractions.Generated;

/// <summary>Provides instance-scoped runtime services used by generated proxies and stubs.</summary>
public interface IRpcRuntimeContext
{
    /// <summary>Gets the codec provider owned by this client or server.</summary>
    IRpcCodecProvider Codecs { get; }

    /// <summary>Gets the byte-writer pool owned by this client or server.</summary>
    IRpcBufferWriterPool Buffers { get; }
}
