// A metadata-only API 6 locator, as in RpcGeneratedAbiV6Tests. No legacy runtime is needed.
[assembly: SharpLink.Abstractions.Generated.SharpLinkGeneratedAssemblyManifest(
    typeof(Producer), 6, 3, "4.1.0", "sharplink-4.0-api6-route64-schema-v1")]

public static class Producer
{
    public static void Register() => throw new InvalidOperationException("Legacy bootstrap executed.");
}

namespace SharpLink.Abstractions.Generated
{
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class SharpLinkGeneratedAssemblyManifestAttribute : Attribute
    {
        public SharpLinkGeneratedAssemblyManifestAttribute(Type owner, int api, int protocol, string generator, string abi) { }
    }
}
