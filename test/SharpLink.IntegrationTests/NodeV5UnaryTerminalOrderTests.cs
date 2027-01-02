using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UnaryPeerCancellationWinsBeforeTheWaitingContinuationResumes(bool disconnect, bool upload)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing)))
            .AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var proxy = peer.CreateProxy<INodeV5Counter>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);

        // Only the RPC inherits this marker. Pause its first continuation
        // after the remote terminal, before the attempt classifies its result.
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var armed = 0;
        var watchdog = 0;
        var marker = new AsyncLocal<bool>(change =>
        {
            if (!change.ThreadContextChanged || !change.CurrentValue ||
                Interlocked.CompareExchange(ref armed, 0, 1) != 1)
                return;
            resumed.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) Volatile.Write(ref watchdog, 1);
        });
        Task<int> pending;
        marker.Value = true;
        try
        {
            pending = upload
                ? proxy.Service.Sum(AsyncEnumerable.Empty<int>(), AsyncEnumerable.Empty<int>(), caller.Token).AsTask()
                : proxy.Service.Add(7, caller.Token).AsTask();
        }
        finally { marker.Value = false; }
        // Keep the physical flush pending so an upload cannot start and
        // resume under the call's execution context before the terminal.
        var length = upload ? 34 : 38;
        var read = await outgoing.Reader.ReadAtLeastAsync(length, ct);
        try
        {
            var bytes = read.Buffer.ToArray();
            Check(bytes.Length == length && bytes[1] == 4 && bytes[2] == 0 &&
                BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)) == 1 &&
                (upload || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(34)) == 7),
                "The peer must receive the entire request before cancelling it.");
            Volatile.Write(ref armed, 1);
            await wire.WriteAsync(6, 0, 1, []);
            await resumed.Task.WaitAsync(ct);
            if (disconnect) peer.Abort();
            else caller.Cancel();
        }
        finally
        {
            Volatile.Write(ref armed, 0);
            release.Set();
            outgoing.Reader.AdvanceTo(read.Buffer.End);
        }

        await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
            error => error.CancellationToken.IsCancellationRequested &&
                error.CancellationToken != caller.Token && error.CancellationToken != ct);
        Check(Volatile.Read(ref watchdog) == 0, "The reply continuation must be released by the later signal.");
    }
}
