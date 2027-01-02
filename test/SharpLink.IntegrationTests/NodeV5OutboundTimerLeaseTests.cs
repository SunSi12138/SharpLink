using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NodeDisposalJoinsAnOutboundTimerAfterTheLogicalResultAndTransportClose(bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var clock = new RetryCancellationClock();
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int disposed = 0;
        try
        {
            var wire = new WirePeer(remote, ct);
            var peer = await OpenBudgetPeerAsync(node, wire, ct);
            var proxy = peer.CreateProxy<INodeV5Counter>();
            var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
            await wire.GrantAsync(0, 1, node.ResolveContract(typeof(INodeV5Counter)).Contract, 0x1000001);
            await preparing.WaitAsync(ct);
            clock.OnDispose = () =>
            {
                disposing.TrySetResult();
                release.Wait(ct);
                Interlocked.Increment(ref disposed);
            };

            var pending = proxy.Service.Add(41, caller.Token).AsTask();
            // Keep the physical receipt outstanding until the logical pipeline
            // has returned its lease. Only the deferred cleanup owns the timer.
            var read = await outgoing.Reader.ReadAtLeastAsync(38, ct);
            try
            {
                var bytes = read.Buffer.ToArray();
                Check(bytes.Length == 38 && bytes[1] == 4 && bytes[2] == 0 &&
                    BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)) == 1 &&
                    BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(34)) == 41, "Missing the submitted Add request.");
                if (cancel)
                {
                    caller.Cancel();
                    await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                        error => error.CancellationToken == caller.Token);
                }
                else
                {
                    await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
                    Check(await pending.WaitAsync(ct) == 42, "A pending physical flush held the logical result.");
                }
                Check(!disposing.Task.IsCompleted, "The request still owns its physical receipt.");
            }
            finally { outgoing.Reader.AdvanceTo(read.Buffer.End); }

            await disposing.Task.WaitAsync(ct);
            await remote.Output.CompleteAsync();
            await peer.Completion.WaitAsync(ct);
            await node.StopAsync(TimeSpan.Zero, ct);
            var dispose = node.DisposeAsync().AsTask();
            Check(node.RegisteredSessionCount == 0 && !node.ProducersDrained.IsCompleted && !dispose.IsCompleted &&
                EndpointLeases(node.RuntimeContext) == 1, "Node disposal lost the timer after its session detached.");
            release.Set();
            await dispose.WaitAsync(ct);
            Check(Volatile.Read(ref disposed) == 1 && node.ProducersDrained.IsCompletedSuccessfully &&
                EndpointLeases(node.RuntimeContext) == 0, "The detached timer did not return its node lease exactly once.");
        }
        finally
        {
            release.Set();
            await node.DisposeAsync().AsTask().WaitAsync(ct);
        }
    }
}
