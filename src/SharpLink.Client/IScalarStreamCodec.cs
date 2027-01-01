namespace SharpLink.Client;

// Internal projections know the binary item layout even when T is JSON,
// object or raw bytes. This is never supplied by an application codec.
internal interface IScalarStreamCodec
{
    int ScalarBytes { get; }
}
