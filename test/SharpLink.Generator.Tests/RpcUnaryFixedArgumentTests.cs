using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public Task OnlyUnaryRequestsWithKnownInlineWidthsReadAtConstantOffsets()
    {
        const string source = """
            using System;
            using System.Buffers;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using SharpLink.Abstractions;
            using SharpLink.Sdk;

            [RpcCodec(typeof(CodeCodec))]
            public readonly record struct Code(int Value);
            [RpcCodecSemanticIdentity(0x01UL, 0x02UL)]
            public sealed class CodeCodec : IRpcCodec<Code>
            {
                public void Serialize(in Code value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
                public Code Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
            }

            [RpcContract]
            public interface IShapes : IService
            {
                ValueTask<int> Read(int count, bool enabled, long amount, CancellationToken token);
                ValueTask<int> Bits(bool enabled, float single, double wide, Guid id, TimeSpan duration, CancellationToken token);
                ValueTask<int> Custom(Code code, int count, CancellationToken token);
                ValueTask<int> Validated(int count, decimal amount, CancellationToken token);
                ValueTask<int> UnknownSize(int count, Half value, CancellationToken token);
                ValueTask<int> Empty(CancellationToken token);
                [Oneway] ValueTask Send(int count, CancellationToken token);
                IAsyncEnumerable<int> Download(int count, CancellationToken token);
                ValueTask<int> Upload(int count, IAsyncEnumerable<int> values, CancellationToken token);
            }
            """;
        var reference = RealAbstractionsCompilationReference.Create();
        EnsureGeneratorOutputCompiles(source, reference);
        var dispatch = GeneratorTestHarness.Run("FixedArgumentShapes", source, [reference]).GeneratedTrees
            .SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Where(method => method.Identifier.ValueText.StartsWith("__Invoke_", StringComparison.Ordinal))
            .Select(method => method.Body!)
            .ToArray();

        BlockSyntax Body(string name) => dispatch.Single(body =>
            body.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(call =>
                call.Expression is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText == name));

        static bool UsesFirstSpan(IfStatementSyntax branch) =>
            branch.Condition.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Any(member => member.Name.Identifier.ValueText == "FirstSpan");

        void AssertDirect(string method, int length, params int[] expectedOffsets)
        {
            var direct = Body(method).DescendantNodes().OfType<IfStatementSyntax>().Single(UsesFirstSpan);
            Ensure(direct.Condition.DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                       .Any(member => member.Name.Identifier.ValueText == "IsSingleSegment") &&
                   direct.Condition.DescendantNodes().OfType<SubpatternSyntax>().Any(pattern =>
                       pattern.GetFirstToken().ValueText == "Length" &&
                       pattern.Pattern is ConstantPatternSyntax { Expression: LiteralExpressionSyntax literal } &&
                       literal.Token.Value is int size && size == length),
                $"{method} requires a single segment of exactly {length} bytes");
            var span = direct.Condition.DescendantNodes().OfType<SingleVariableDesignationSyntax>().Single();
            var offsets = direct.Statement.DescendantNodes().OfType<ElementAccessExpressionSyntax>()
                .Where(access => access.Expression is IdentifierNameSyntax name &&
                    name.Identifier.ValueText == span.Identifier.ValueText)
                .Select(access => access.ArgumentList.Arguments.Single().Expression is LiteralExpressionSyntax
                    { Token.Value: int offset } ? offset : -1);
            Ensure(offsets.SequenceEqual(expectedOffsets), $"{method} must use packed constant offsets");
        }

        AssertDirect("Read", 13, 0, 4, 5);
        AssertDirect("Bits", 37, 0, 1, 5, 13, 29);
        foreach (var name in new[] { "Custom", "Validated", "UnknownSize", "Empty", "Send", "Download", "Upload" })
            Ensure(!Body(name).DescendantNodes().OfType<IfStatementSyntax>().Any(UsesFirstSpan),
                $"{name} must stay on the sequence reader");
        return Task.CompletedTask;
    }
}
