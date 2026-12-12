using System;
using System.Threading.Tasks;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    private static string DemandContract(string methods) => BuildSource($$"""
        namespace SharpLink.Abstractions { public class SharpLinkCallContextSnapshot {} public readonly struct SharpLinkCallContextValue {} public readonly struct SharpLinkParentDeadline {} }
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
               optedInCode.Contains("arg_context = entryDeadline.Snapshot", StringComparison.Ordinal),
            "the isolated prepared stub must declare the method's actual context demand");
        var checkedInput = ordinaryCode.IndexOf("Request contains trailing data.", StringComparison.Ordinal);
        var deadlineGate = ordinaryCode.IndexOf("entryDeadline.ThrowIfExpired();", StringComparison.Ordinal);
        var handler = ordinaryCode.IndexOf("impl.Echo(", StringComparison.Ordinal);
        Ensure(checkedInput >= 0 && checkedInput < deadlineGate && deadlineGate < handler,
            "a context-free executor must gate user-code entry after decoding");
    }

    [Test]
    public void ExplicitCallContextValueDoesNotChangeWireIdentityOrEncodeContext()
    {
        const string value = "SharpLink.Abstractions.SharpLinkCallContextValue";
        var plain = DemandContract("ValueTask<int> Echo(int value, CancellationToken cancel);");
        var explicitValue = DemandContract($"ValueTask<int> Echo(int value, CancellationToken cancel, {value} context = default);");
        var a = GetGeneratedManifest(plain);
        var b = GetGeneratedManifest(explicitValue);
        Ensure(ExtractGeneratedMethodId(a, "Echo") == ExtractGeneratedMethodId(b, "Echo") &&
               ExtractGeneratedRpcAssemblyHash(a) == ExtractGeneratedRpcAssemblyHash(b),
            "value injection must preserve method and assembly wire identities");
        var generated = string.Join("\n", RunGeneratorAndGetSources(explicitValue));
        Ensure(generated.Contains("UsesCallContextValue = true", StringComparison.Ordinal) &&
               generated.Contains("arg_context = entryDeadline.GetCallContextValue();", StringComparison.Ordinal) &&
               generated.Contains("context.SessionId is not null", StringComparison.Ordinal) &&
               !generated.Contains($"IRpcCodec<global::{value}>", StringComparison.Ordinal),
            "the executor receives server facts; the proxy rejects caller-supplied facts without a payload codec");
        EnsureHasRule(DemandContract($"ValueTask<int> Echo({value} v = default, SharpLink.Abstractions.SharpLinkCallContextSnapshot? c = null);"),
            "SHARPLINK054");
    }

    [Test]
    public void OutboundDeadlineIsNeitherARequestFieldNorAnInboundCapability()
    {
        const string parent = "SharpLink.Abstractions.SharpLinkParentDeadline";
        const string value = "SharpLink.Abstractions.SharpLinkCallContextValue";
        const string method = "ValueTask<int> Echo(int x, int y, CancellationToken cancel";
        var plain = DemandContract(method + ");");
        var nested = DemandContract(method + $", {parent} cap = default, {value} call = default);");
        var a = GetGeneratedManifest(plain);
        var b = GetGeneratedManifest(nested);
        Ensure(ExtractGeneratedMethodId(a, "Echo") == ExtractGeneratedMethodId(b, "Echo") &&
               ExtractGeneratedRpcAssemblyHash(a) == ExtractGeneratedRpcAssemblyHash(b),
            "the optional outgoing deadline cannot change a route or the wire manifest");
        var generated = string.Join("\n", RunGeneratorAndGetSources(nested));
        Ensure(generated.Contains("cancel, cap)", StringComparison.Ordinal) &&
               generated.Contains("arg_cap = default;", StringComparison.Ordinal) &&
               generated.Contains("arg_call = entryDeadline.GetCallContextValue();", StringComparison.Ordinal) &&
               !generated.Contains($"IRpcCodec<global::{parent}>", StringComparison.Ordinal),
            "only the client channel consumes the parent; the handler receives a new server value");
        EnsureHasRule(DemandContract($"ValueTask<int> Read({parent} cap);"), "SHARPLINK054");
        EnsureHasRule(DemandContract($"ValueTask<int> Read({parent} a = default, {parent} b = default);"), "SHARPLINK054");
        EnsureHasRule(DemandContract($"ValueTask<int> Read({value} call = default, {parent} cap = default);"), "SHARPLINK054");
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
