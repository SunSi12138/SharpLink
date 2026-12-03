using System.Reflection;
using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

// Exercise the actual emitted private helper, not a copied implementation.
// The TCP M01 experiment separately proves the production route uses it.
public sealed class GeneratedUnaryResultOwnerTests
{
    private delegate ValueTask WriteResult<T>(ValueTask<T> task, IRpcCodec<T> codec,
        IBufferWriter<byte> output, bool responseNullable);

    private static WriteResult<T> Bind<T>()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        var contractType = typeof(ICallContextDemandService);
        var locator = contractType.Assembly.GetCustomAttribute<SharpLinkGeneratedAssemblyManifestAttribute>()!;
        var manifest = (ISharpLinkGeneratedAssemblyManifest)Activator.CreateInstance(locator.ManifestType)!;
        var contract = manifest.Contracts.Single(c => c.ContractType == contractType);
        var stub = contract.StubFactory(context.Codecs);
        var pool = stub.GetType().GetNestedType("__UnaryResultPool`1", BindingFlags.NonPublic)!
            .MakeGenericType(typeof(T));
        return pool.GetMethod("WriteAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<WriteResult<T>>();
    }

    [Test]
    [Arguments("success", false)]
    [Arguments("success", true)]
    [Arguments("fault", false)]
    [Arguments("cancel", false)]
    [Arguments("codec", false)]
    public async Task GeneratedOwnerConsumesOnceAndRestoresProducerContext(string outcome, bool race)
    {
        var write = Bind<int>();
        var ambient = new AsyncLocal<int>();
        var codec = new IntCodec(ambient, outcome == "codec");
        var writer = new ArrayBufferWriter<byte>();
        var input = new Input<int>(race);
        ambient.Value = 31;
        var completion = write(input.ValueTask, codec, writer, false);
        ambient.Value = 72;
        var observed = completion.AsTask();
        if (!race)
        {
            Require(!observed.IsCompleted, "handler truly suspended");
            await Task.Run(() =>
            {
                ambient.Value = 83;
                if (outcome == "fault")
                    input.Fail(new InvalidOperationException("handler-fault"));
                else if (outcome == "cancel")
                    input.Fail(new OperationCanceledException("handler-cancel"));
                else
                    input.Complete(42);
                Require(ambient.Value == 83, "producer execution context restored");
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Exception? failure = null;
        try { await observed.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception e) { failure = e; }
        Require(input.Registrations == 1 && input.Consumptions == 1,
            "original input registered and consumed exactly once");
        Require(ambient.Value == 72, "caller ambient context unchanged");
        if (outcome == "success")
        {
            Require(failure is null && codec.Calls == 1 && codec.SeenAmbient == 31 &&
                BinaryPrimitives.ReadInt32LittleEndian(writer.WrittenSpan) == (race ? 0 : 42),
                "result serialized exactly once in the original request context");
        }
        else if (outcome == "cancel")
            Require(failure is OperationCanceledException && observed.IsCanceled && codec.Calls == 0 && writer.WrittenCount == 0,
                "cancellation remains cancellation without serialization");
        else if (outcome == "fault")
            Require(failure is InvalidOperationException { Message: "handler-fault" } && codec.Calls == 0 && writer.WrittenCount == 0,
                "handler exception preserved without serialization");
        else
            Require(failure is InvalidOperationException { Message: "codec-fault" } && codec.Calls == 1 &&
                codec.SeenAmbient == 31 && writer.WrittenCount == 0, "codec failure and context preserved");
    }

    [Test]
    public async Task GeneratedOwnerDoesNotReuseBeforeInlinePublicationExits()
    {
        var write = Bind<int>();
        var ambient = new AsyncLocal<int>();
        var first = new Input<int>();
        var firstWriter = new ArrayBufferWriter<byte>();
        var firstCodec = new IntCodec(ambient, false);
        var pending = write(first.ValueTask, firstCodec, firstWriter, false);
        var awaiter = pending.ConfigureAwait(false).GetAwaiter();
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowPublicationExit = new ManualResetEventSlim();
        awaiter.UnsafeOnCompleted(() =>
        {
            try
            {
                awaiter.GetResult();
                consumed.TrySetResult();
                if (!allowPublicationExit.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("test did not release producer");
            }
            catch (Exception e) { consumed.TrySetException(e); }
        });
        var publisher = Task.Run(() => first.Complete(1));
        try
        {
            await consumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(!publisher.IsCompleted, "consumer exited GetResult while producer is still publishing");
            // More than the retained capacity, with all input owners live at once.
            // Their completions are consumed in reverse on another thread.
            for (var batch = 0; batch < 3; batch++)
            {
                const int count = 96;
                var inputs = new Input<int>[count];
                var writers = new ArrayBufferWriter<byte>[count];
                var completions = new Task[count];
                for (var i = 0; i < count; i++)
                {
                    inputs[i] = new Input<int>();
                    writers[i] = new ArrayBufferWriter<byte>();
                    completions[i] = write(inputs[i].ValueTask, new IntCodec(ambient, false), writers[i], false).AsTask();
                }
                await Task.Run(() =>
                {
                    for (var i = count - 1; i >= 0; i--)
                        inputs[i].Complete(1000 + i);
                }).WaitAsync(TimeSpan.FromSeconds(5));
                await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(5));
                for (var i = 0; i < count; i++)
                    Require(inputs[i].Registrations == 1 && inputs[i].Consumptions == 1 &&
                        BinaryPrimitives.ReadInt32LittleEndian(writers[i].WrittenSpan) == 1000 + i,
                        "concurrent result must never access another request's codec or writer");
            }
            Require(first.Consumptions == 1 && firstCodec.Calls == 1 &&
                BinaryPrimitives.ReadInt32LittleEndian(firstWriter.WrittenSpan) == 1, "first result untouched");
        }
        finally
        {
            allowPublicationExit.Set();
            await publisher.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task GeneratedOwnerValidatesNullAndPreservesSuppressedFlowFallback()
    {
        var write = Bind<string>();
        var input = new Input<string>();
        var writer = new ArrayBufferWriter<byte>();
        var codec = new StringCodec();
        var completion = write(input.ValueTask, codec, writer, false).AsTask();
        input.Complete(null!);
        try
        {
            await completion.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException("non-nullable response accepted");
        }
        catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.Internal) { }
        Require(input.Consumptions == 1 && codec.Calls == 0, "null validation before codec");
        var next = new Input<string>();
        ValueTask pending;
        using (ExecutionContext.SuppressFlow())
            pending = write(next.ValueTask, codec, writer, true);
        var finished = pending.AsTask();
        next.Complete(null!);
        await finished.WaitAsync(TimeSpan.FromSeconds(5));
        Require(next.Consumptions == 1 && codec.Calls == 1, "nullable response accepted under suppressed flow");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private sealed class Input<T>(bool completeDuringRegistration = false) : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> _core;
        public ValueTask<T> ValueTask => new(this, _core.Version);
        public int Registrations { get; private set; }
        public int Consumptions { get; private set; }
        public void Complete(T value) => _core.SetResult(value);
        public void Fail(Exception error) => _core.SetException(error);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public T GetResult(short token)
        {
            Consumptions++;
            return _core.GetResult(token);
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Registrations++;
            if (completeDuringRegistration) _core.SetResult(default!);
            _core.OnCompleted(continuation, state, token, flags);
        }
    }

    private sealed class IntCodec(AsyncLocal<int> ambient, bool fail) : IRpcCodec<int>
    {
        public int Calls { get; private set; }
        public int SeenAmbient { get; private set; }
        public void Serialize(in int value, IBufferWriter<byte> output)
        {
            Calls++;
            SeenAmbient = ambient.Value;
            ambient.Value = 99;
            if (fail) throw new InvalidOperationException("codec-fault");
            BinaryPrimitives.WriteInt32LittleEndian(output.GetSpan(sizeof(int)), value);
            output.Advance(sizeof(int));
        }
        public int Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }

    private sealed class StringCodec : IRpcCodec<string>
    {
        public int Calls { get; private set; }
        public void Serialize(in string value, IBufferWriter<byte> output) => Calls++;
        public string? Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }
}
