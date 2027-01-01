using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    [Arguments("string[]", "int", "")]
    [Arguments("int", "string[]", "")]
    [Arguments("System.Collections.Generic.IAsyncEnumerable<string[]>", "int", "")]
    [Arguments("System.Collections.Generic.Dictionary<string, string[]>", "int", "")]
    [Arguments("Order", "int", "public sealed class Order { [SharpLink.Sdk.RpcMember(1)] public string[] Items { get; set; } = []; }")]
    public void NestedCollectionUseSiteChangesOnlyReachableBindings(string argument, string response, string dto)
    {
        string Create(bool nullable, bool discoverable)
        {
            var definition = $$"""
                #nullable enable
                {{dto}}
                [SharpLink.Sdk.RpcContract]
                {{(discoverable ? "[SharpLink.Abstractions.SharpLinkDiscoverable]" : "")}}
                public interface IOrders : SharpLink.Sdk.IService
                {
                    ValueTask<{{response}}> Read({{argument}} items, CancellationToken ct);
                    ValueTask<int> Ping(int value, CancellationToken ct);
                }
                """;
            if (nullable) definition = definition.Replace("string[]", "string?[]", System.StringComparison.Ordinal);
            return GenerateIdentityManifest("StoreContracts", BuildSource(definition), Platform.AnyCpu);
        }

        var strict = Create(false, true);
        var relaxed = Create(true, true);
        var hidden = Create(true, false);
        Ensure(ExtractGeneratedMethodId(strict, "Read") == ExtractGeneratedMethodId(relaxed, "Read"),
            "A nullability annotation changed the dispatch method ID.");
        Ensure(Signature(strict, "Read") != Signature(relaxed, "Read") &&
            ExtractGeneratedRpcAssemblyHash(strict) != ExtractGeneratedRpcAssemblyHash(relaxed),
            "The nested collection policy did not change the method binding and owner.");
        Ensure(Signature(strict, "Ping") == Signature(relaxed, "Ping"),
            "An unrelated method was invalidated.");
        Ensure(Signature(relaxed, "Read") == Signature(hidden, "Read") &&
            ExtractGeneratedRpcAssemblyHash(relaxed) == ExtractGeneratedRpcAssemblyHash(hidden),
            "Publishing discovery metadata changed the static assembly identity.");

        static string Signature(string source, string name) => CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Single(node => node.Type.ToString() == "SharpLinkGeneratedMethodDescriptor" &&
                node.ArgumentList!.Arguments[0].Expression is LiteralExpressionSyntax text && text.Token.ValueText == name)
            .Initializer!.Expressions.OfType<AssignmentExpressionSyntax>()
            .Single(item => item.Left.ToString() == "SignatureHash").Right.ToString();
    }
}
