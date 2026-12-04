using System.Reflection;
using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

// Exercise the actual emitted private helper, not a copied implementation.
// The TCP M01 experiment separately proves the production route uses it.
public sealed partial class GeneratedUnaryResultOwnerTests
{
    private delegate ValueTask WriteResult<T>(ValueTask<T> task, IRpcCodec<T> codec,
        IBufferWriter<byte> output, bool responseNullable);

    private static WriteResult<T> Bind<T>(Type? contractType = null)
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build();
        contractType ??= typeof(ICallContextDemandService);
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
            await input.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
    [NotInParallel]
    public async Task GeneratedOwnerDoesNotReuseBeforeInlinePublicationExits()
    {
        // Use a dedicated actual generated stub/closed TResult pool, not the int
        // pool shared by the other tests. Keep one free slot for the held owner.
        var write = Bind<long>(typeof(IGeneratedOwnerPublicationService));
        // This original identity test exercises the explicit-context delegate route.
        // The separate neutral test below observes the persistent builder identity.
        var ambient = new AsyncLocal<object?> { Value = new object() };
        var first = new Input<long>();
        var firstWriter = new ArrayBufferWriter<byte>();
        var firstCodec = new LongCodec();
        var pending = write(first.ValueTask, firstCodec, firstWriter, false);
        var firstOwner = first.RegisteredOwner;
        var slots = SlotsOf(firstOwner);
        var awaiter = pending.ConfigureAwait(false).GetAwaiter();
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowPublicationExit = new ManualResetEventSlim();
        awaiter.UnsafeOnCompleted(() =>
        {
            try
            {
                awaiter.GetResult();
                consumed.TrySetResult();
                if (!allowPublicationExit.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("test did not release producer");
                publicationExited.TrySetResult();
            }
            catch (Exception error)
            {
                consumed.TrySetException(error);
                publicationExited.TrySetException(error);
            }
        });
        var publisher = Task.Run(() => first.Complete(1));
        void StillPublishing()
        {
            Require(!allowPublicationExit.IsSet && !publisher.IsCompleted && !publicationExited.Task.IsCompleted,
                "the original publication barrier must still be held");
            Require(!slots.Cast<object?>().Any(item => ReferenceEquals(item, firstOwner)),
                "the original owner must not be retained before publication exits");
        }

        try
        {
            await consumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            StillPublishing();
            for (var batch = 0; batch < 3; batch++)
            {
                const int count = 63;
                var inputs = new Input<long>[count];
                var writers = new ArrayBufferWriter<byte>[count];
                var completions = new Task[count];
                for (var i = 0; i < count; i++)
                {
                    inputs[i] = new Input<long>();
                    writers[i] = new ArrayBufferWriter<byte>();
                    completions[i] = write(inputs[i].ValueTask, new LongCodec(), writers[i], false).AsTask();
                    Require(!ReferenceEquals(inputs[i].RegisteredOwner, firstOwner),
                        "an in-flight publication must never be rented by another RPC");
                    StillPublishing();
                }
                await Task.Run(() =>
                {
                    for (var i = count - 1; i >= 0; i--)
                        inputs[i].Complete(1000 + i);
                }).WaitAsync(TimeSpan.FromSeconds(5));
                await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(5));
                StillPublishing();
                for (var i = 0; i < count; i++)
                    Require(inputs[i].Registrations == 1 && inputs[i].Consumptions == 1 &&
                        BinaryPrimitives.ReadInt64LittleEndian(writers[i].WrittenSpan) == 1000 + i,
                        "other generated owners complete independently");
            }
            Require(first.Consumptions == 1 && firstCodec.Calls == 1 &&
                BinaryPrimitives.ReadInt64LittleEndian(firstWriter.WrittenSpan) == 1, "first result untouched");
        }
        finally
        {
            allowPublicationExit.Set();
            await publisher.WaitAsync(TimeSpan.FromSeconds(5));
            // A timed-out callback fails even if it already signaled consumption.
            await publicationExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Require(slots.Cast<object?>().Count(item => ReferenceEquals(item, firstOwner)) == 1,
            "original owner becomes retained only after publication exits");
        var reused = new Input<long>[64];
        var done = new Task[reused.Length];
        var owners = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < reused.Length; i++)
        {
            reused[i] = new Input<long>();
            done[i] = write(reused[i].ValueTask, new LongCodec(), new ArrayBufferWriter<byte>(), false).AsTask();
            Require(owners.Add(reused[i].RegisteredOwner), "no duplicate owner rental");
        }
        Require(owners.Contains(firstOwner), "the exact previously blocked owner is reusable after both exits");
        for (var i = 0; i < reused.Length; i++)
            reused[i].Complete(i);
        await Task.WhenAll(done).WaitAsync(TimeSpan.FromSeconds(5));
        Require(reused.All(source => source.Registrations == 1 && source.Consumptions == 1),
            "all re-rented sources consumed once");
        ambient.Value = null;
    }

    private static Array SlotsOf(object owner)
        => (Array)owner.GetType().GetField("Slots", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    private sealed class LongCodec : IRpcCodec<long>
    {
        public int Calls { get; private set; }
        public void Serialize(in long value, IBufferWriter<byte> output)
        {
            Calls++;
            BinaryPrimitives.WriteInt64LittleEndian(output.GetSpan(sizeof(long)), value);
            output.Advance(sizeof(long));
        }
        public long Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }

    [Test]
    public async Task GeneratedOwnerValidatesNullAndPreservesSuppressedFlowFallback()
    {
        var write = Bind<string>();
        var input = new Input<string>();
        var writer = new ArrayBufferWriter<byte>();
        var codec = new StringCodec();
        var completion = write(input.ValueTask, codec, writer, false).AsTask();
        await input.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
        await next.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        next.Complete(null!);
        await finished.WaitAsync(TimeSpan.FromSeconds(5));
        Require(next.Consumptions == 1 && codec.Calls == 1, "nullable response accepted under suppressed flow");
    }

    [Test]
    public async Task PersistentOwnerConsumesImmediateCompletionWithoutLosingResult()
    {
        var write = Bind<int>();
        var ambient = new AsyncLocal<int>();
        for (var i = 0; i < 128; i++)
        {
            var source = new Input<int>();
            var writer = new ArrayBufferWriter<byte>();
            var codec = new IntCodec(ambient, false);
            ambient.Value = i + 1;
            var pending = write(source.ValueTask, codec, writer, false);
            ambient.Value = -1;
            // Completion may race registration or immediately follow it.
            // Only the input's single consumption is externally required.
            source.Complete(i);
            await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Require(source.Registrations is 0 or 1 && source.Consumptions == 1 &&
                codec.Calls == 1 && codec.SeenAmbient == i + 1 &&
                BinaryPrimitives.ReadInt32LittleEndian(writer.WrittenSpan) == i && ambient.Value == -1,
                "registration timing may differ; consumption/context/result must be correct");
        }
    }

    [Test]
    public async Task PersistentOwnerDoesNotRetainRequestContextCodecOrWriter()
    {
        var write = Bind<int>();
        var references = new List<WeakReference>();
        // Run outside this test's async state machine so its locals cannot
        // accidentally keep the objects alive through the verification GCs.
        await Task.Run(() =>
        {
            for (var i = 0; i < 128; i++)
                references.AddRange(CompleteWithUniqueContext(write, i));
        }).WaitAsync(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 5 && references.Any(r => r.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Yield();
        }
        Require(references.All(r => !r.IsAlive),
            $"retained owners kept {references.Count(r => r.IsAlive)} of {references.Count} request references");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CompleteWithUniqueContext(WriteResult<int> write, int value)
    {
        var ambient = new AsyncLocal<object?>();
        var marker = new object();
        ambient.Value = marker;
        var source = new Input<int>();
        var writer = new ArrayBufferWriter<byte>();
        var codec = new ReferenceContextCodec(ambient, marker);
        var references = new WeakReference[] { new(marker), new(codec), new(writer), new(source) };
        var completion = write(source.ValueTask, codec, writer, false).AsTask();
        ambient.Value = null;
        source.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        source.Complete(value);
        completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Require(ambient.Value is null && codec.Calls == 1 && source.Consumptions == 1 &&
            BinaryPrimitives.ReadInt32LittleEndian(writer.WrittenSpan) == value, "context and result");
        return references;
    }

    [Test]
    public async Task NeutralOwnerRearmsSameBuilderWithoutRetainingNonNeutralRequests()
    {
        // A unique closed result type avoids interference from other tests or the
        // real contract's int RPCs. A plain unflowed thread supplies actual neutral EC.
        var write = Bind<long>();
        var finished = new TaskCompletionSource<WeakReference[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { finished.TrySetResult(ExerciseNeutralAndFallback(write)); }
            catch (Exception exception) { finished.TrySetException(exception); }
        })
        {
            IsBackground = true
        };
        using (ExecutionContext.SuppressFlow())
            thread.Start();
        var references = await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Require(thread.Join(TimeSpan.FromSeconds(5)), "neutral probe thread exited");
        for (var i = 0; i < 5 && references.Any(r => r.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Yield();
        }
        Require(references.All(r => !r.IsAlive),
            "a retained neutral builder must not keep non-neutral request context or resources alive");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ExerciseNeutralAndFallback(WriteResult<long> write)
    {
        var ownerType = write.Method.DeclaringType!.GetNestedType("Owner", BindingFlags.NonPublic)!;
        if (ownerType.ContainsGenericParameters)
            ownerType = ownerType.MakeGenericType(typeof(long));
        var neutralField = ownerType.GetField("s_neutralContext", BindingFlags.NonPublic | BindingFlags.Static)!;
        var slotsField = ownerType.GetField("Slots", BindingFlags.NonPublic | BindingFlags.Static)!;
        var builderField = ownerType.GetField("_builder", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var armedField = ownerType.GetField("_builderArmed", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var neutral = ExecutionContext.Capture();
        Require(neutral is not null && SpinWait.SpinUntil(
            () => ReferenceEquals(neutralField.GetValue(null), neutral), TimeSpan.FromSeconds(5)),
            "unflowed neutral snapshot initialized and matched; do not silently test fallback");

        var ambient = new AsyncLocal<object?>();
        var producer = new object();
        object? registrationState = null;
        object? retainedOwner = null;
        Task? persistentBuilder = null;

        WeakReference[] Call(long value, object? request, bool race = false, bool queued = false)
        {
            ambient.Value = request;
            var source = new Input<long>(race, queued);
            var codec = new LongContextCodec(ambient, request);
            var writer = new ArrayBufferWriter<byte>();
            var references = new[] { new WeakReference(codec), new WeakReference(writer), new WeakReference(source) };
            var output = write(source.ValueTask, codec, writer, false).AsTask();
            source.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            ambient.Value = producer;
            if (!race)
                source.Complete(value);
            output.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Require(ReferenceEquals(ambient.Value, producer), "completion must restore producer ambient");
            ambient.Value = null;
            Require(source.Registrations == 1 && source.Consumptions == 1 && codec.Calls == 1 &&
                BinaryPrimitives.ReadInt64LittleEndian(writer.WrittenSpan) == (race ? 0 : value),
                "single original registration/consumption, exact serialization");
            // Inline sources have completed publication before Complete returns.
            // Inspect only our generated owner's fields, not private CLR internals.
            if (!race && !queued)
            {
                var owner = ((Array)slotsField.GetValue(null)!).Cast<object?>().Single(item => item is not null)!;
                Require((bool)armedField.GetValue(owner)!, "actual neutral builder route was armed");
                var builder = ((AsyncTaskMethodBuilder)builderField.GetValue(owner)!).Task;
                if (retainedOwner is null)
                {
                    retainedOwner = owner;
                    persistentBuilder = builder;
                    registrationState = source.RegistrationState;
                    Require(registrationState is not null, "actual input registration state");
                }
                else
                {
                    Require(ReferenceEquals(owner, retainedOwner) && ReferenceEquals(builder, persistentBuilder),
                        "same owner and private builder reused, including after fallback");
                    if (request is null)
                        Require(ReferenceEquals(source.RegistrationState, registrationState),
                            "neutral registration reuses original continuation state");
                }
            }
            return references;
        }

        _ = Call(11, null);
        var marker = new object();
        var markerReference = new WeakReference(marker);
        var weak = Call(12, marker);
        marker = null!;
        _ = Call(13, null);

        // Force the actual neutral builder's completion publication to remain
        // on the producer's stack after its consumer has already exited GetResult.
        // Rent other neutral owners while that join is incomplete.
        var blocked = new Input<long>();
        var blockedWriter = new ArrayBufferWriter<byte>();
        var blockedCodec = new LongContextCodec(ambient, null);
        var blockedResult = write(blocked.ValueTask, blockedCodec, blockedWriter, false);
        blocked.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        var awaiter = blockedResult.ConfigureAwait(false).GetAwaiter();
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publicationExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedOwner = retainedOwner!;
        Require(ReferenceEquals(blocked.RegistrationState, registrationState), "the original neutral owner was rented");
        var slots = SlotsOf(blockedOwner);
        void StillPublishing()
        {
            Require(!publicationExited.Task.IsCompleted && !slots.Cast<object?>().Any(item => ReferenceEquals(item, blockedOwner)),
                "original neutral publication still owns its state and cannot be retained");
        }
        using var release = new ManualResetEventSlim();
        awaiter.UnsafeOnCompleted(() =>
        {
            try
            {
                awaiter.GetResult();
                consumed.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("neutral publication was not released");
                publicationExited.TrySetResult();
            }
            catch (Exception exception)
            {
                consumed.TrySetException(exception);
                publicationExited.TrySetException(exception);
            }
        });
        var publisher = Task.Run(() => blocked.Complete(21));
        try
        {
            consumed.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Require(!publisher.IsCompleted, "neutral publication still owns its state");
            StillPublishing();
            var inputs = new Input<long>[96];
            var completions = new Task[inputs.Length];
            var writers = new ArrayBufferWriter<byte>[inputs.Length];
            var codecs = new LongContextCodec[inputs.Length];
            for (var i = 0; i < inputs.Length; i++)
            {
                inputs[i] = new Input<long>();
                writers[i] = new ArrayBufferWriter<byte>();
                codecs[i] = new LongContextCodec(ambient, null);
                completions[i] = write(inputs[i].ValueTask, codecs[i], writers[i], false).AsTask();
                Require(inputs[i].Registrations == 1 &&
                    !ReferenceEquals(inputs[i].RegistrationState, blocked.RegistrationState),
                    "neutral registration cannot re-rent an owner whose publication has not exited");
                StillPublishing();
            }
            for (var i = inputs.Length - 1; i >= 0; i--)
                inputs[i].Complete(1000 + i);
            Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Require(!publisher.IsCompleted, "neutral publisher still blocked after the entire batch");
            StillPublishing();
            for (var i = 0; i < inputs.Length; i++)
                Require(inputs[i].Consumptions == 1 && codecs[i].Calls == 1 &&
                    BinaryPrimitives.ReadInt64LittleEndian(writers[i].WrittenSpan) == 1000 + i,
                    "concurrent neutral result owners remain distinct");
            Require(((Array)slotsField.GetValue(null)!).Cast<object?>().Count(item => item is not null) <= 64,
                "bounded neutral owner retention");
        }
        finally
        {
            release.Set();
            publisher.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            publicationExited.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        Require(slots.Cast<object?>().Any(item => ReferenceEquals(item, blockedOwner)) || persistentBuilder!.IsCompletedSuccessfully,
            "after publication exit, retain the original owner or complete its private builder on overflow");
        Require(blocked.Consumptions == 1 && blockedCodec.Calls == 1 &&
            BinaryPrimitives.ReadInt64LittleEndian(blockedWriter.WrittenSpan) == 21,
            "blocked neutral result remains untouched");

        _ = Call(14, null, queued: true);
        _ = Call(15, null, race: true);
        return [markerReference, .. weak];
    }

    private sealed class LongContextCodec(AsyncLocal<object?> ambient, object? expected) : IRpcCodec<long>
    {
        public int Calls { get; private set; }
        public void Serialize(in long value, IBufferWriter<byte> output)
        {
            Require(ReferenceEquals(ambient.Value, expected), "serialization runs in original request context");
            ambient.Value = new object();
            Calls++;
            BinaryPrimitives.WriteInt64LittleEndian(output.GetSpan(sizeof(long)), value);
            output.Advance(sizeof(long));
        }
        public long Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }

    private sealed class ReferenceContextCodec(AsyncLocal<object?> ambient, object expected) : IRpcCodec<int>
    {
        public int Calls { get; private set; }
        public void Serialize(in int value, IBufferWriter<byte> output)
        {
            Require(ReferenceEquals(ambient.Value, expected), "unique request context must reach serialization");
            Calls++;
            BinaryPrimitives.WriteInt32LittleEndian(output.GetSpan(sizeof(int)), value);
            output.Advance(sizeof(int));
        }
        public int Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    internal sealed class Input<T>(bool completeDuringRegistration = false, bool asyncContinuations = false) : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> _core = new() { RunContinuationsAsynchronously = asyncContinuations };
        public ValueTask<T> ValueTask => new(this, _core.Version);
        public int Registrations { get; private set; }
        public int Consumptions { get; private set; }
        public object? RegistrationState { get; private set; }
        public TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public object RegisteredOwner => RegistrationState is Action { Target: { } owner } &&
            owner.GetType().Name.StartsWith("Owner", StringComparison.Ordinal)
            ? owner : throw new InvalidOperationException("actual generated private owner was not registered");
        internal bool MatchesRegisteredOwner(object owner)
        {
            if (RegistrationState is Action action)
                return ReferenceEquals(action.Target, owner);
            // Compare the actual registration state with the generated owner's
            // public builder Task, never reflect private CLR state-machine fields.
            return RegistrationState is Task task &&
                ReadOwnerField(owner, "_builderArmed") is true &&
                ReferenceEquals(((AsyncTaskMethodBuilder)ReadOwnerField(owner, "_builder")!).Task, task);
        }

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
            RegistrationState = state;
            if (completeDuringRegistration) _core.SetResult(default!);
            _core.OnCompleted(continuation, state, token, flags);
            Registered.TrySetResult();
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

// Dedicated generated pool identity, independent of all existing result tests.
[RpcContract]
public interface IGeneratedOwnerPublicationService : IService
{
    [NonCancellable]
    ValueTask<long> ValueAsync();
}

[RpcService]
public sealed class GeneratedOwnerPublicationService : IGeneratedOwnerPublicationService
{
    public ValueTask<long> ValueAsync() => ValueTask.FromResult(7L);
}
