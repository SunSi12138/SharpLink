using System;
using System.Threading.Tasks;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    private static string DemandContract(string methods) => BuildSource($$"""
        namespace SharpLink.Abstractions { public class SharpLinkCallContextSnapshot {} }
        [SharpLink.Sdk.RpcContract]
        public interface IProbe : SharpLink.Sdk.IService
        {
            {{methods}}
        }
        """);

    [Test]
    public void CallContextDemandIsLocalToPreparedServerCode()
    {
        const string signature = "ValueTask<int> Echo(int value, CancellationToken cancel";
        var plain = DemandContract(signature + ");");
        var injected = DemandContract(signature + ", SharpLink.Abstractions.SharpLinkCallContextSnapshot? context = null);");
        var a = GetGeneratedManifest(plain);
        var b = GetGeneratedManifest(injected);
        Ensure(ExtractGeneratedMethodId(a, "Echo") == ExtractGeneratedMethodId(b, "Echo") &&
               ExtractGeneratedRpcAssemblyHash(a) == ExtractGeneratedRpcAssemblyHash(b),
            "the injected parameter is not part of the route or wire compatibility identity");

        var ordinaryCode = string.Join("\n", RunGeneratorAndGetSources(plain));
        var optedInCode = string.Join("\n", RunGeneratorAndGetSources(injected));
        Ensure(ordinaryCode.Contains("CanOmitCallContext = true", StringComparison.Ordinal) &&
               !optedInCode.Contains("CanOmitCallContext = true", StringComparison.Ordinal) &&
               optedInCode.Contains("arg_context = global::SharpLink.Abstractions.SharpLinkCallContext.Current", StringComparison.Ordinal),
            "the isolated prepared stub must declare the method's actual context demand");
        var checkedInput = ordinaryCode.IndexOf("Request contains trailing data.", StringComparison.Ordinal);
        var deadlineGate = ordinaryCode.IndexOf("entryDeadline.ThrowIfExpired();", StringComparison.Ordinal);
        var handler = ordinaryCode.IndexOf("impl.Echo(", StringComparison.Ordinal);
        Ensure(checkedInput >= 0 && checkedInput < deadlineGate && deadlineGate < handler,
            "a context-free executor must gate user-code entry after decoding");
    }

    [Test]
    public void CallContextCannotDistinguishWireOverloadsOrRequireAClientValue()
    {
        EnsureHasRule(DemandContract("ValueTask<int> Read(SharpLink.Abstractions.SharpLinkCallContextSnapshot context);"),
            "SHARPLINK054");
        EnsureHasRule(DemandContract("ValueTask<int> Read(int n); ValueTask<int> Read(int n, SharpLink.Abstractions.SharpLinkCallContextSnapshot? context = null);"),
            "SHARPLINK054");
    }
}
