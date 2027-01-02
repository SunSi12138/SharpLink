// The SDK and runtime compile the same constants independently. Generated
// assemblies embed their own literal stamps, never the consuming runtime's.
namespace SharpLink;

internal static class GeneratedContractVersion
{
    internal const int Api = 7;
    internal const int Protocol = 4;
    internal const ushort MinorVersion = 0;
    internal const ushort MinimumCompatibleMinorVersion = 0;
    internal const int Schema = 1;
    internal const string AbiIdentity = "sharplink-5.0-api7-protocol4-schema-v1";
}
