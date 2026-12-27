using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public Task OnlyEligibleTypedUnaryAndSingleInputStubsPoolPendingResponseWrites()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using SharpLink.Sdk;
            public sealed class Payload { public int Value { get; set; } }
            [RpcContract]
            public interface IShapes : IService
            {
                ValueTask<int> First(CancellationToken token);
                ValueTask<int> Second(CancellationToken token);
                Task<int> TaskValue(CancellationToken token);
                ValueTask<Payload> ConcreteCodec(CancellationToken token);
                ValueTask<int> Upload(IAsyncEnumerable<int> input, CancellationToken token);
                ValueTask<int> MultiUpload(IAsyncEnumerable<int> first, IAsyncEnumerable<int> second, CancellationToken token);
                Task<int> TaskUpload(IAsyncEnumerable<int> input, CancellationToken token);
                IAsyncEnumerable<int> Duplex(IAsyncEnumerable<int> input, CancellationToken token);
                ValueTask<Payload> ConcreteUpload(IAsyncEnumerable<int> input, CancellationToken token);
                ValueTask Confirm(CancellationToken token);
            }
            """;
        var reference = RealAbstractionsCompilationReference.Create();
        EnsureGeneratorOutputCompiles(source, reference);
        var stub = RunGeneratorAndGetSources(source, reference)
            .Single(text => text.Contains("private sealed class __Stub_", StringComparison.Ordinal));
        const string ordinaryWrite = "__UnaryResultPool<int>.WriteAsync(pending,";
        const string interceptedWrite = "__UnaryResultPool<int>.WriteAsync(__typedPending,";
        var dispatchBodies = CSharpSyntaxTree.ParseText(stub).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(method => method.Identifier.ValueText.StartsWith("__Invoke_", StringComparison.Ordinal))
            .Select(method => method.Body!)
            .ToArray();
        var eligible = dispatchBodies.Where(body =>
            body.ToString().Contains("__UnaryResultPool<int>.WriteAsync(", StringComparison.Ordinal)).ToArray();
        Ensure(dispatchBodies.Length == 10 && eligible.Length == 2 &&
               eligible.Any(body => body.ToString().Contains("impl.First(", StringComparison.Ordinal)) &&
               eligible.Any(body => body.ToString().Contains("impl.Second(", StringComparison.Ordinal)) &&
               eligible.All(body =>
               {
                   var text = body.ToString();
                   return CountOccurrences(text, "if (__UnaryResultPool<int>.Enabled)") == 2 &&
                          CountOccurrences(text, ordinaryWrite) == 1 &&
                          CountOccurrences(text, interceptedWrite) == 1;
               }) &&
               CountOccurrences(stub, "__UnaryResultPool<int>.WriteAsync(") == 4 &&
               CountOccurrences(stub, "private static class __UnaryResultPool<TResult>") == 1 &&
               CountOccurrences(stub, "PoolingAsyncValueTaskMethodBuilder") == 3 &&
               stub.Contains("!typeof(__UnaryResultPool<TResult>).IsCollectible", StringComparison.Ordinal) &&
               stub.Contains("ManualResetValueTaskSourceCore<bool>", StringComparison.Ordinal) &&
               stub.Contains("SlotsPerShard = 8", StringComparison.Ordinal) &&
               stub.Contains("IAsyncStateMachine", StringComparison.Ordinal) &&
               stub.Contains("ReferenceEquals(context, Volatile.Read(ref s_neutralContext))", StringComparison.Ordinal) &&
               stub.Contains("owner._builder.Start(ref owner)", StringComparison.Ordinal) &&
               stub.Contains("_builder.AwaitUnsafeOnCompleted(ref awaiter, ref self)", StringComparison.Ordinal) &&
               stub.Contains("ExecutionContext.Run(context, CompleteContext, this)", StringComparison.Ordinal) &&
               !stub.Contains("WakeSignal", StringComparison.Ordinal) &&
               stub.Contains("Interlocked.Exchange(ref _outputContinuation, OutputCompleted)", StringComparison.Ordinal) &&
               stub.Contains("Interlocked.CompareExchange(ref _outputContinuation, continuation, null)", StringComparison.Ordinal) &&
               stub.Contains("ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true)", StringComparison.Ordinal) &&
               stub.Contains("void IThreadPoolWorkItem.Execute()", StringComparison.Ordinal) &&
               stub.Contains("_completion.OnCompleted(continuation, state, token, flags)", StringComparison.Ordinal) &&
               stub.Contains("Interlocked.Or(ref _lifetime, ProducerExited) == ConsumerExited", StringComparison.Ordinal) &&
               stub.Contains("Interlocked.Or(ref _lifetime, ConsumerExited) == ProducerExited", StringComparison.Ordinal),
            "use one bounded private result owner per stub/result type, with explicit context and publication/consumption join; preserve collectible fallback");
        var eligibleUploads = dispatchBodies.Where(body =>
            body.ToString().Contains("__AwaitPooledClientStreamResultAsync_", StringComparison.Ordinal)).ToArray();
        Ensure(eligibleUploads.Length == 2 &&
               eligibleUploads.Any(body => body.ToString().Contains("impl.Upload(", StringComparison.Ordinal)) &&
               eligibleUploads.Any(body => body.ToString().Contains("impl.MultiUpload(", StringComparison.Ordinal)) &&
               eligibleUploads.All(body => CountOccurrences(body.ToString(), "if (__ClientStreamResultLifetime<int>.Poolable)") == 2) &&
               CountOccurrences(stub, "__AwaitPooledClientStreamResultAsync_") == 6 &&
               stub.Contains("!typeof(__ClientStreamResultLifetime<TResult>).IsCollectible", StringComparison.Ordinal),
            "pending client-stream ValueTask responses (single and multi-stream) reuse the compiler box; keep the collectible fallback");
        foreach (var body in eligible)
        {
            var branches = body.DescendantNodes().OfType<IfStatementSyntax>().ToArray();
            var ordinary = branches.Single(branch => branch.Condition.ToString() == "pending.IsCompletedSuccessfully");
            var intercepted = branches.Single(branch => branch.Condition.ToString() == "!__typedPending.IsCompletedSuccessfully");
            Ensure(ordinary.Statement.ToString().Contains("var result = pending.Result;", StringComparison.Ordinal) &&
                   ordinary.Else!.Statement.ToString().Contains(ordinaryWrite, StringComparison.Ordinal) &&
                   intercepted.Statement.ToString().Contains(interceptedWrite, StringComparison.Ordinal) &&
                   body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>().Any(declaration =>
                       declaration.SpanStart > intercepted.Span.End &&
                       declaration.ToString() == "var result = __typedPending.GetAwaiter().GetResult();"),
                "both Unary branches write completed values directly and reserve the shared owner for pending responses");
        }
        return Task.CompletedTask;
    }
}
