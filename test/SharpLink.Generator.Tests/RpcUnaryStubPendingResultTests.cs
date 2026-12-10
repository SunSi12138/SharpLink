using System;
using System.Linq;
using System.Threading.Tasks;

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
        Ensure(CountOccurrences(stub, "if (__UnaryResultPool<int>.Enabled)") == 2 &&
               CountOccurrences(stub, "__UnaryResultPool<int>.WriteAsync(") == 2 &&
               CountOccurrences(stub, "PoolingAsyncValueTaskMethodBuilder") == 2 &&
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
        Ensure(CountOccurrences(stub, "if (__ClientStreamResultLifetime<int>.Poolable)") == 1 &&
               CountOccurrences(stub, "__AwaitPooledClientStreamResultAsync_") == 2 &&
               stub.Contains("!typeof(__ClientStreamResultLifetime<TResult>).IsCollectible", StringComparison.Ordinal),
            "only the pending single-input ValueTask response reuses the compiler box; keep the collectible fallback");
        const string sync = "if (pending.IsCompletedSuccessfully)";
        var firstSync = stub.IndexOf(sync, StringComparison.Ordinal);
        var firstResult = stub.IndexOf("var result = pending.Result;", StringComparison.Ordinal);
        var firstPool = stub.IndexOf("if (__UnaryResultPool<int>.Enabled)", StringComparison.Ordinal);
        Ensure(firstSync >= 0 && firstSync < firstResult && firstResult < firstPool,
            "completed values stay on the existing direct response writer");
        return Task.CompletedTask;
    }
}
