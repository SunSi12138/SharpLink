using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.SdkOnlyPackageSmoke;

[RpcContract, SharpLinkDiscoverable]
public interface IEchoService : IService
{
    ValueTask<string> EchoAsync(string value, CancellationToken cancellationToken);
}

// This project references only SharpLink.Sdk. Both publication and raw access must
// compile without the optional schema model or its JSON interpreter.
public static class EchoSchema
{
    public static ReadOnlySpan<byte> Read() => SharpLinkGeneratedSchemas.Get<IEchoService>();
}
