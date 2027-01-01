using System.Runtime.CompilerServices;
using SharpLink;
#if PEER
using System.Diagnostics;
using SharpLink.Abstractions;
using SharpLink.Schema;
#else
using SharpLink.AotSmoke;
#endif

// Reject runtime roll-forward and accidentally launching a managed build for a native row.
var runtime = $"net{Environment.Version.Major}.{Environment.Version.Minor}";
var backend = RuntimeFeature.IsDynamicCodeSupported ? "jit" : "nativeaot";
if (runtime != args[0] || backend != args[1])
    throw new InvalidDataException($"Unexpected runtime {runtime} {backend}.");

#if PEER
var child = new ProcessStartInfo(args[2]);
child.ArgumentList.Add(args[3]);
child.ArgumentList.Add(args[4]);
var expectedTag = CodecVectorChecks.EnvironmentTagFor($".NETCoreApp,Version=v{args[3][3..]}");
var entry = new SharpLinkSchemaEntry(518, "CodecVectors", new RpcHash128(1, 1));
var schema = new SharpLinkContractSchema(entry.ContractName, "1", entry.ContractId, [], [])
{
    AssemblyHash = entry.AssemblyHash
};
Console.WriteLine(CodecVectorChecks.EnvironmentTag);
await CodecVectorExchange.RunAsync(new(entry, SharpLinkSchemaCodec.Encode(schema)), child, expectedTag);
#else
if (args[2] == "--single-service")
{
    await SingleServiceProbe.RunAsync();
    return 0;
}
if (args[2] != "--layout-echo")
    throw new InvalidDataException("Expected the static layout protocol.");
return LayoutEcho.Run();
#endif
