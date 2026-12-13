using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    private const int SnapshotPeak = 4;
    private const int SnapshotWindow = 512;
    private const int SnapshotRounds = 6;

    // Select /*/*/RuntimeAssemblyIntegrationTests/GeneratedDtoSnapshotPoolsReturnToIdleAndReleaseTheirOwners
    // explicitly in a dedicated process: the probe forces full collections and inspects the
    // current BCL's ConcurrentBag layout. It is not part of the normal integration test workload.
    [Test, Explicit]
    public async Task GeneratedDtoSnapshotPoolsReturnToIdleAndReleaseTheirOwners()
    {
        var owners = await ExerciseSnapshotOwnerAsync();
        await ExpectSnapshotCollectionAsync(owners, "owner exit");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<TrackedWeakReferences> ExerciseSnapshotOwnerAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var service = new SnapshotUpload();
        await using var harness = await DynamicHarness.CreateAsync(
            configureClient: client => client.UseRuntime(SetWindow),
            configureServer: server => server.UseRuntime(SetWindow).ReplaceService<ISnapshotUpload>(service));
        var client = (SharpLinkClient)harness.Client;
        var proxy = client.CreateProxy<ISnapshotUpload>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var provider = RpcGeneratedCodecResolver.GetProvider(client.RuntimeContext, typeof(ISnapshotUpload));
        var codec = (IRpcSizedCodec<SnapshotParent>)provider.GetCodec<SnapshotParent>();
        var parent = SnapshotField(codec, "__snapshotPool");
        var childCodec = SnapshotField(codec, "__sizedCodec_0");
        var child = SnapshotField(childCodec, "__snapshotPool");
        var owners = new TrackedWeakReferences();
        owners.Add("runtime", client.RuntimeContext);
        owners.Add("parent codec", codec);
        owners.Add("child codec", childCodec);
        owners.Add("parent pool", parent);
        owners.Add("child pool", child);

        // Hold this exact pair of generated codecs across both controlled return modes and TCP.
        var payloads = await Task.Factory.StartNew(() => ExerciseReturnThreads(codec, parent, child, ct),
            ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Ensure(payloads.Count == 3 * 2 * SnapshotPeak * SnapshotRounds, "Incomplete controlled payload witness");
        await ExpectSnapshotCollectionAsync(payloads, "controlled payloads");

        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var connection))
            throw new InvalidOperationException("Missing prepared connection.");
        var registry = (ServerConnectionRegistry)SnapshotField(harness.Server, "_connectionRegistry");
        var peer = registry.SnapshotActive().Single();
        var up = DirectionalCreditIntegrationTests.FlowOf(connection.Session, SnapshotWindow);
        var down = DirectionalCreditIntegrationTests.FlowOf(peer.Session, SnapshotWindow);
        // TCP uses the runtime scheduler, not the two deterministic workers above. Record its
        // additional return queues rather than assuming the thread pool has a fixed size.
        var inputs = new TrackedWeakReferences();
        for (var round = 0; round < SnapshotRounds; round++)
        {
            service.Read = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = Enumerable.Range(0, SnapshotPeak)
                .Select(_ => proxy.Service.UploadAsync(SnapshotItems(inputs), ct).AsTask()).ToArray();
            try
            {
                // Each stream fits one item. The second must hold both generated snapshots.
                await DirectionalCreditIntegrationTests.UntilAsync(() => up.PendingSendCreditWaiterCount == SnapshotPeak, ct);
                Ensure(Count(parent) == 0 && Count(child) == 0, "TCP did not rent the controlled snapshot pairs");
            }
            finally
            {
                service.Read.TrySetResult();
            }
            Ensure((await Task.WhenAll(calls).WaitAsync(ct)).All(n => n == 2), "Incomplete upload");
            await DirectionalCreditIntegrationTests.UntilAsync(() =>
                selector.TryGetConnection(out var current) && ReferenceEquals(current, connection) &&
                ReferenceEquals(registry.SnapshotActive().SingleOrDefault(), peer) &&
                connection.ActiveCallCount == 0 && connection.PendingCalls.ActiveCount == 0 &&
                connection.PendingCalls.ActiveInputProducerCount == 0 && peer.ActiveCalls == 0 &&
                peer.CallCancellations.Count == 0 && peer.PreparedBindings.Snapshot().Users == 0 &&
                DirectionalCreditIntegrationTests.WholeCredit(connection.Session, up) &&
                DirectionalCreditIntegrationTests.WholeCredit(peer.Session, down), ct);
            SamplePools(parent, child, "TCP", round);
        }

        Ensure(inputs.Count == 3 * 2 * SnapshotPeak * SnapshotRounds, "Incomplete TCP payload witness");
        await ExpectSnapshotCollectionAsync(inputs, "TCP payloads");
        Ensure(ReferenceEquals(codec, provider.GetCodec<SnapshotParent>()), "Codec owner changed");
        SamplePools(parent, child, "idle after GC", SnapshotRounds, owners);
        return owners;

        static void SetWindow(SharpLinkRuntimeOptions options)
            => options.FlowControl.StreamReceiveWindowBytes = SnapshotWindow;
        static int Count(object bag) => ((ICollection)bag).Count;
    }

    private static TrackedWeakReferences ExerciseReturnThreads(IRpcSizedCodec<SnapshotParent> codec,
        object parent, object child, CancellationToken ct)
    {
        var payloads = new TrackedWeakReferences();
        var captureThread = Environment.CurrentManagedThreadId;
        using var returns = new BlockingCollection<(IRpcSizedCodecSnapshot[] Batch, TaskCompletionSource<int> Done)>();
        var worker = Task.Factory.StartNew(() =>
        {
            foreach (var (batch, done) in returns.GetConsumingEnumerable())
            {
                try
                {
                    foreach (var snapshot in batch)
                        codec.ReleaseSnapshot(snapshot);
                    done.SetResult(Environment.CurrentManagedThreadId);
                }
                catch (Exception error)
                {
                    done.SetException(error);
                }
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            foreach (var cross in new[] { false, true })
            {
                var observed = 0;
                (int Parent, int Child) first = default;
                for (var round = 0; round < SnapshotRounds; round++)
                {
                    var batch = new IRpcSizedCodecSnapshot[SnapshotPeak];
                    for (var i = 0; i < batch.Length; i++)
                    {
                        var value = CreateSnapshotItem(payloads);
                        if (!codec.TryGetEncodedSize(value, out var bytes, out var snapshot) ||
                            snapshot is null || bytes is <= SnapshotWindow / 2 or > SnapshotWindow)
                            throw new InvalidOperationException($"Expected one generated item per credit window, bytes={bytes}.");
                        batch[i] = snapshot;
                    }
                    var thread = Environment.CurrentManagedThreadId;
                    if (cross)
                    {
                        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                        returns.Add((batch, done), ct);
                        thread = done.Task.WaitAsync(ct).GetAwaiter().GetResult();
                    }
                    else
                    {
                        foreach (var snapshot in batch)
                            codec.ReleaseSnapshot(snapshot);
                    }
                    Ensure((thread != captureThread) == cross && (round == 0 || observed == thread),
                        "Unstable controlled return worker");
                    observed = thread;
                    var slots = SamplePools(parent, child, $"capture={captureThread} return={thread}", round);
                    if (round == 0)
                        first = slots;
                    Ensure(first == slots, "Backing grew despite fixed owner, peak and return thread");
                }
            }
        }
        finally
        {
            returns.CompleteAdding();
            worker.GetAwaiter().GetResult();
        }
        return payloads;
    }

    private static (int Parent, int Child) SamplePools(object parent, object child, string arm, int round,
        TrackedWeakReferences? owners = null)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        return (Sample("parent", parent), Sample("child", child));

        int Sample(string name, object pool)
        {
            var count = 0;
            foreach (var shell in (IEnumerable)pool)
            {
                Ensure(seen.Add(shell), "Duplicate snapshot return");
                foreach (var field in shell.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
                    Ensure(field.FieldType.IsValueType || field.GetValue(shell) is null, $"Retained {field.Name}");
                owners?.Add(name + " shell", shell);
                count++;
            }
            Ensure(count == SnapshotPeak, $"Expected {SnapshotPeak} {name} shells after drain, got {count}");
            var workers = new HashSet<int>();
            var slots = 0;
            for (var queue = SnapshotField(pool, "_workStealingQueues"); queue is not null;
                 queue = ReadSnapshotField(queue, "_nextQueue"))
            {
                var array = (Array)SnapshotField(queue, "_array");
                Ensure(seen.Add(array), "Shared or repeated backing array");
                owners?.Add(name + " backing", array);
                slots += array.Length;
                workers.Add((int)SnapshotField(queue, "_ownerThreadId"));
            }
            Ensure(slots >= count && workers.Count != 0, "Missing backing references");
            Console.WriteLine($"DTO {arm} round={round} {name} shells={count} " +
                $"queueOwners={workers.Count} ids={string.Join(',', workers.Order())} backingSlots={slots}");
            return slots;
        }
    }

    private static object SnapshotField(object target, string field)
        => ReadSnapshotField(target, field) ?? throw new InvalidOperationException($"Null {field}");

    private static object? ReadSnapshotField(object target, string field)
        => (target.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingFieldException(target.GetType().Name, field)).GetValue(target);

    private static async Task ExpectSnapshotCollectionAsync(TrackedWeakReferences references, string phase)
    {
        Ensure(references.Count != 0, "Empty witness");
        for (var i = 0; i < 10 && references.AnyAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Yield();
        }
        Ensure(!references.AnyAlive, $"{phase} retained {references.AliveNames}");
        Console.WriteLine($"DTO {phase}: collected {references.Count}/{references.Count}");
    }

    private static SnapshotParent CreateSnapshotItem(TrackedWeakReferences tracked)
    {
        var item = new SnapshotParent { Text = new string('a', 90), Child = new() { Text = new string('b', 45) } };
        lock (tracked)
        {
            tracked.Add("parent text", item.Text);
            tracked.Add("child", item.Child);
            tracked.Add("child text", item.Child.Text);
        }
        return item;
    }

    private static async IAsyncEnumerable<SnapshotParent> SnapshotItems(TrackedWeakReferences tracked)
    {
        await Task.CompletedTask;
        yield return CreateSnapshotItem(tracked);
        yield return CreateSnapshotItem(tracked);
    }

    private sealed class SnapshotUpload : ISnapshotUpload
    {
        internal volatile TaskCompletionSource Read = null!;

        public async ValueTask<int> UploadAsync(IAsyncEnumerable<SnapshotParent> items, CancellationToken ct)
        {
            await Read.Task.WaitAsync(ct);
            var count = 0;
            await foreach (var item in items.WithCancellation(ct))
            {
                Ensure(item.Text.Length == 90 && item.Child.Text.Length == 45, "Wrong generated bytes");
                count++;
            }
            return count;
        }
    }
}

[RpcContract]
public interface ISnapshotUpload : IService
{
    ValueTask<int> UploadAsync(IAsyncEnumerable<SnapshotParent> items, CancellationToken cancellationToken);
}

[RpcSerializable]
public sealed class SnapshotParent
{
    [RpcMember(1)] public string Text { get; set; } = string.Empty;
    [RpcMember(2)] public SnapshotChild Child { get; set; } = new();
}

[RpcSerializable]
public sealed class SnapshotChild
{
    [RpcMember(1)] public string Text { get; set; } = string.Empty;
}
