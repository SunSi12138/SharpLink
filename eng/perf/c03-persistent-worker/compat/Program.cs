using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.C03BuilderCompatibility;

[RpcContract]
public interface ICompatibilityUnary : IService
{
    [NonCancellable]
    ValueTask<int> InvokeAsync();
}

public sealed class CompatibilityUnary : ICompatibilityUnary
{
    internal ValueTask<int> Input;
    public ValueTask<int> InvokeAsync() => Input;
}

internal static class Program
{
    private const int Live = 96;
    private const int Retained = 64;

    private static int Main(string[] args)
    {
        var enableTpl = args.Length == 1 && args[0] == "tpl";
        using var tpl = enableTpl ? new TplWitness() : null;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var contract = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
            .SelectMany(manifest => manifest.Contracts)
            .Single(item => item.ContractType == typeof(ICompatibilityUnary));
        var stub = contract.StubFactory(runtime.Codecs);
        Require(stub.TryPrepareMethod(contract.Methods.Single().MethodId, out var prepared),
            "actual generated Unary method prepared");
        Require(prepared.CanOmitCallContext, "eligible context-free method");
        var bridge = new Bridge();
        var service = new CompatibilityUnary();
        var method = prepared.Descriptor;
        var neutral = ExecutionContext.Capture();
        Require(neutral is not null, "main thread captures neutral context");
        var nextId = 0L;

        ValueTask Start(ValueTask<int> input, IBufferWriter<byte> writer)
        {
            service.Input = input;
            try
            {
                return prepared.Execute(service, bridge, in method, ++nextId,
                    ReadOnlySequence<byte>.Empty, writer, CancellationToken.None);
            }
            finally { service.Input = default; }
        }

        static Exception? Consume(ValueTask output)
        {
            Require(SpinWait.SpinUntil(() => output.IsCompleted, TimeSpan.FromSeconds(5)),
                "output completion");
            try { output.GetAwaiter().GetResult(); return null; }
            catch (Exception error) { return error; }
        }

        Task? known = null;
        var deadline = Stopwatch.GetTimestamp();
        // A cold owner may legitimately take the fallback before its neutral
        // snapshot is published. This is a correctness warmup, not a perf trial.
        do
        {
            var source = new Source();
            var writer = new ArrayBufferWriter<byte>();
            var output = Start(source.Value, writer);
            Require(source.Registrations == 1 && !output.IsCompleted, "genuine pending warmup");
            source.Complete(1);
            Require(Consume(output) is null && source.Consumptions == 1 && writer.WrittenCount == 4, "warmup result");
            known = source.State as Task;
            if (known is null) Thread.Yield();
        } while (known is null && Stopwatch.GetElapsedTime(deadline) < TimeSpan.FromSeconds(5));
        var builder = known ?? throw new InvalidOperationException("actual neutral builder not observed");
        var firstId = builder.Id;

        for (var round = 0; round < 32; round++)
        {
            for (var outcome = 0; outcome < 4; outcome++)
            {
                var input = new Source();
                var writer = new ArrayBufferWriter<byte>();
                var reject = new RejectingWriter();
                var output = Start(input.Value, outcome == 3 ? reject : writer);
                Require(!output.IsCompleted && input.Registrations == 1 &&
                    ReferenceEquals(input.State, builder), "actual persistent builder registration");
                Exception? expected = outcome switch
                {
                    1 => new InvalidOperationException("handler"),
                    2 => new OperationCanceledException(new CancellationToken(true)),
                    3 => reject.Error,
                    _ => null
                };
                if (outcome is 1 or 2) input.Fail(expected!);
                else input.Complete(round);
                var failure = Consume(output);
                Require(input.Consumptions == 1 && ReferenceEquals(expected, failure) &&
                    !builder.IsCompleted, "same builder after one consumption, including fault/cancel/codec fault");
                if (outcome == 0)
                    Require(BinaryPrimitives.ReadInt32LittleEndian(writer.WrittenSpan) == round, "serialized value");
            }
            var taskSource = new TaskCompletionSource<int>();
            var taskWriter = new ArrayBufferWriter<byte>();
            var taskOutput = Start(new ValueTask<int>(taskSource.Task), taskWriter);
            Require(!taskOutput.IsCompleted, "genuinely pending Task-backed input");
            taskSource.SetResult(round);
            Require(Consume(taskOutput) is null && BinaryPrimitives.ReadInt32LittleEndian(taskWriter.WrittenSpan) == round,
                "Task-backed result");
        }
        // Saturation verifies actual CLR Task identity and terminal lifetime,
        // without private runtime reflection or a copied async state machine.
        var sources = new Source[Live];
        var outputs = new ValueTask[Live];
        var writers = new ArrayBufferWriter<byte>[Live];
        var tasks = new Task[Live];
        for (var i = 0; i < Live; i++)
        {
            sources[i] = new Source();
            writers[i] = new ArrayBufferWriter<byte>();
            outputs[i] = Start(sources[i].Value, writers[i]);
            tasks[i] = sources[i].State as Task ?? throw new InvalidOperationException("neutral path not armed");
            Require(!outputs[i].IsCompleted && sources[i].Registrations == 1, "all genuinely suspended");
        }
        Require(tasks.Distinct(ReferenceEqualityComparer.Instance).Count() == Live &&
            tasks.Contains(builder), "distinct live builder per invocation and earlier identity reused");
        for (var i = 0; i < Live; i++)
            sources[i].Complete(i);
        for (var i = 0; i < Live; i++)
            Require(Consume(outputs[i]) is null && sources[i].Consumptions == 1 &&
                BinaryPrimitives.ReadInt32LittleEndian(writers[i].WrittenSpan) == i, "overflow output");
        Require(tasks.Count(task => task.IsCompletedSuccessfully) == Live - Retained &&
            tasks.Count(task => !task.IsCompleted) == Retained, "bounded retention and overflow completion");
        if (tpl is not null)
        {
            Require(tpl.Begins.TryGetValue(firstId, out var begins) && begins == 1,
                "one diagnostic operation begin for the repeatedly rearmed builder");
            foreach (var task in tasks)
            {
                Require(tpl.Begins.TryGetValue(task.Id, out begins) && begins == 1,
                    "one TPL operation begin per actual builder");
                tpl.Ends.TryGetValue(task.Id, out var ends);
                Require(ends == (task.IsCompletedSuccessfully ? 1 : 0),
                    "diagnostic operation ends exactly once on overflow, not on every RPC");
            }
        }
        Require(ReferenceEquals(ExecutionContext.Capture(), neutral), "no caller context contamination");
        Console.WriteLine($"C03_BUILDER_COMPAT_PASS runtime={RuntimeInformation.FrameworkDescription}; " +
            $"dynamic={RuntimeFeature.IsDynamicCodeCompiled}; debugger={Debugger.IsAttached}; tpl={enableTpl}; " +
            $"entries={bridge.Entries}; completedOverflow={Live - Retained}; retained={Retained}; " +
            $"tplBegins={tpl?.Begins.Count ?? 0}; tplEnds={tpl?.Ends.Count ?? 0}");
        return 0;
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private sealed class Source : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;
        internal ValueTask<int> Value => new(this, _core.Version);
        internal int Registrations { get; private set; }
        internal int Consumptions { get; private set; }
        internal object? State { get; private set; }
        internal void Complete(int value) => _core.SetResult(value);
        internal void Fail(Exception error) => _core.SetException(error);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public int GetResult(short token)
        {
            Consumptions++;
            return _core.GetResult(token);
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Registrations++;
            State = state;
            _core.OnCompleted(continuation, state, token, flags);
        }
    }

    private sealed class RejectingWriter : IBufferWriter<byte>
    {
        internal InvalidOperationException Error { get; } = new("codec-writer");
        public void Advance(int count) => throw Error;
        public Memory<byte> GetMemory(int sizeHint = 0) => throw Error;
        public Span<byte> GetSpan(int sizeHint = 0) => throw Error;
    }

    private sealed class Bridge : IRpcGeneratedServerBridge
    {
        internal int Entries { get; private set; }
        public void EnsureUserCodeEntry(long requestId) => Entries++;
        public IAsyncEnumerable<T> CreateInboundStream<T>(long requestId, ushort streamId, IRpcCodec<T> codec,
            bool payloadNullable, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask PumpOutboundStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> codec, RpcMethodDescriptor method, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class TplWitness : EventListener
    {
        internal readonly ConcurrentDictionary<int, int> Begins = new();
        internal readonly ConcurrentDictionary<int, int> Ends = new();
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Threading.Tasks.TplEventSource")
                EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x28);
        }
        protected override void OnEventWritten(EventWrittenEventArgs data)
        {
            if (data.Payload is not { Count: > 0 } payload || payload[0] is not int taskId)
                return;
            if (data.EventName == "TraceOperationBegin")
                Begins.AddOrUpdate(taskId, 1, static (_, value) => value + 1);
            else if (data.EventName == "TraceOperationEnd")
                Ends.AddOrUpdate(taskId, 1, static (_, value) => value + 1);
        }
    }
}
