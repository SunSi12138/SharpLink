using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LastNodeKeepsSharedRuntimeThroughDetachedUploadCleanup(bool deadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        const int budget = 1024 * 1024;
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .Configure(o => o.MaxPooledDtoSnapshotBytes = budget).Build();
        using var pool = ((IRpcSnapshotPoolProvider)runtime.Codecs).SnapshotPools!.CreateSibling();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        var node = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime)
            .UseLimits(new() { CallTimeout = TimeSpan.FromSeconds(2) })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        await using var cleanup = new ChangeCleanup(node);
        runtime.Dispose();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var dto = new SnapshotParent { Text = "parent", Child = new() { Text = "child" } };
        var codec = (IRpcSizedCodec<SnapshotParent>)runtime.Codecs.GetCodec<SnapshotParent>();
        Check(codec.TryGetEncodedSize(dto, out _, out var seed) && seed != null, "Missing warm-up snapshot.");
        codec.ReleaseSnapshot(seed);
        int warm = pool.Remaining;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaning = new TaskCompletionSource<IRpcByteBufferWriter>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int returned = 0;

        async IAsyncEnumerable<SnapshotParent> Upload([EnumeratorCancellation] CancellationToken token = default)
        {
            Check(codec.TryGetEncodedSize(dto, out int size, out var snapshot) && snapshot != null, "Missing upload snapshot.");
            var writer = runtime.Buffers.Rent();
            try
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
                yield return dto;
            }
            finally
            {
                try
                {
                    cleaning.SetResult(writer);
                    await release.Task.WaitAsync(ct);
                    codec.SerializeSized(dto, writer, size, snapshot);
                    var decoded = runtime.Codecs.GetCodec<SnapshotParent>().Deserialize(new ReadOnlySequence<byte>(writer.WrittenMemory));
                    Check(writer.WrittenCount == size && decoded.Text == dto.Text && decoded.Child.Text == dto.Child.Text,
                        "The detached producer lost its captured DTO.");
                }
                finally
                {
                    runtime.Buffers.Return(writer);
                    codec.ReleaseSnapshot(snapshot);
                }
                // Upload failures cannot replace a selected result. Record success for the test thread.
                if (runtime.Buffers.CountRetainedCopiesForTests(writer) == 1 && pool.Remaining == warm)
                    Interlocked.Increment(ref returned);
            }
        }

        var call = peer.GetProxy<ISnapshotUpload>().UploadAsync(Upload(), ct).AsTask();
        try
        {
            await wire.GrantAsync(0, 1, node.ResolveContract(typeof(ISnapshotUpload)).Contract, 0x1000001);
            await wire.ReadAsync(4, 0, 1);
            await wire.WriteAsync(9, 0, 1, [1, 0]);
            await entered.Task.WaitAsync(ct);
            if (deadline)
            {
                clock.Advance(node.Limits.CallTimeout);
                await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
                (await wire.ReadAsync(6, 0, 1)).End([]);
            }
            else
            {
                await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
                Check(await call.WaitAsync(ct) == 42, "An early reply waited for upload cleanup.");
            }
            var held = await cleaning.Task.WaitAsync(ct);
            await peer.DisposeAsync().AsTask().WaitAsync(ct);
            await node.StopAsync(TimeSpan.Zero, ct);
            var disposing = node.DisposeAsync().AsTask();
            Check(node.RegisteredSessionCount == 0 && !node.ProducersDrained.IsCompleted && !disposing.IsCompleted &&
                EndpointLeases(runtime) == 1 && pool.Remaining > warm && pool.Remaining < budget &&
                runtime.Buffers.CountRetainedCopiesForTests(held) == 0 && held.WrittenCount == 0,
                "Session detach returned the last node lease or reclaimed the upload's live storage.");
        }
        finally { release.TrySetResult(); }

        await node.DisposeAsync().AsTask().WaitAsync(ct);
        Check(returned == 1 && node.ProducersDrained.IsCompletedSuccessfully && EndpointLeases(runtime) == 0 &&
            pool.Remaining == budget && runtime.Buffers.RetainedCountForTests == 0,
            "The upload did not restore its own leases before the last node retired the shared pools.");
    }
}
