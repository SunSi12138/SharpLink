using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class DrainPipe(Pipe input, Pipe output) : ITransportConnection
    {
        public string Id { get; } = Guid.NewGuid().ToString();
        public PipeReader Input => input.Reader;
        public PipeWriter Output => output.Writer;
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;

        public async ValueTask DisposeAsync()
        {
            await Output.CompleteAsync();
            await Input.CompleteAsync();
        }
    }

    private sealed class DrainPipeFactory(ITransportConnection transport) : IClientTransportFactory
    {
        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => new(transport);
        public ValueTask DisposeAsync() => default;
    }

    [Test]
    public async Task DrainedCannotPassQueuedRouteRejections()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        // Every physical flush blocks until the independent peer consumes it.
        var replies = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        await node.StartAsync(ct);
        var wire = new WirePeer(remote, ct);
        var peer = await OpenDrainPeerAsync(node.OpenSessionAsync("wire", ct), wire, 3, ct);

        // Hold more than three writer batches behind the very first reply.
        const int count = 65;
        for (int id = 1; id <= count; ++id)
            await wire.WriteAsync(4, 1, id, WireRequest(0x1000001, I32(id)));
        await wire.WriteAsync(10, 0, 0, I64(0));
        while (peer.State == PeerSessionState.Active) await Task.Delay(1, ct);
        Check(peer.State == PeerSessionState.Draining, "The peer disconnected before draining.");
        var drain = peer.InitiateGoAwayAsync(ct).AsTask();

        bool boundary = false;
        int rejected = 0;
        while (!boundary || rejected < count)
        {
            var packet = await remote.Input.ReadAtLeastAsync(16, ct);
            Check(packet.Buffer.Length >= 16, "The transport closed before the last rejection.");
            byte kind = packet.Buffer.Slice(1, 1).FirstSpan[0];
            remote.Input.AdvanceTo(packet.Buffer.Start);
            if (kind == 10 && !boundary)
            {
                (await wire.ReadAsync(10, 1, 0)).End(I64(count));
                boundary = true;
                continue;
            }
            Check(kind == 5, $"Opcode {kind} passed {count - rejected} pending rejections.");
            (await wire.ReadAsync(5, 1, ++rejected)).End([22, 0, 0, 0, 0, 0, 0, 0]);
        }
        (await wire.ReadAsync(11, 1, 0)).End([]);
        await wire.WriteAsync(11, 0, 0, []);
        await drain.WaitAsync(ct);
    }
}
