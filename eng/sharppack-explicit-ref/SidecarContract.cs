using SharpLink.Sdk;
using SharpLink.Serializer.SharpPack;

[assembly: RpcCodecRoute(RpcCodecScope.All, typeof(SharpPackRpcCodecAdapter))]

namespace SharpPackRefExperiment;

// Intentionally not [SharpPackable]: this is the real SharpLink-generated
// SharpPack sidecar path, not the separately compiled upstream generator.
public sealed class SidecarReading
{
    public int Id { get; set; }
    public List<int>? Samples { get; set; }
}

[RpcContract]
public interface IExperimentFeed : IService
{
    IAsyncEnumerable<SidecarReading> ReadAsync(int readingCount, CancellationToken cancellationToken);
}
