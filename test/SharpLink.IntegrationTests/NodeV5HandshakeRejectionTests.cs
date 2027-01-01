using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class RejectionTransport(Pipe input, Pipe output, bool failCleanup) : ITransportConnection
    {
        internal readonly TaskCompletionSource Closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly IOException Cleanup = new("Rejection cleanup failed.");
        internal int Disposals;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public PipeReader Input => input.Reader;
        public PipeWriter Output => output.Writer;
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            Closing.TrySetResult();
            await Release.Task;
            await Output.CompleteAsync();
            await Input.CompleteAsync();
            if (failCleanup) throw Cleanup;
        }
    }

    [Test]
    [Arguments("auth", false, false)]
    [Arguments("auth", false, true)]
    [Arguments("auth", true, false)]
    [Arguments("auth", true, true)]
    [Arguments("bind", false, false)]
    [Arguments("bind", false, true)]
    [Arguments("bind", true, false)]
    [Arguments("bind", true, true)]
    [Arguments("inventory", false, false)]
    [Arguments("inventory", false, true)]
    [Arguments("inventory", true, false)]
    [Arguments("inventory", true, true)]
    public async Task HandshakeRejectionReturnsThePermitBeforeWritingTheError(string reason, bool incoming, bool fail)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var input = new Pipe();
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var transport = new RejectionTransport(input, output, fail);
        await using var remote = new DrainPipe(output, input);
        var wire = new WirePeer(remote, ct);
        var pipe = "n5-rejected-" + Guid.NewGuid().ToString("N");
        var limits = new NodeLimits { MaxHandshakes = 1, MaxSessions = 2 };
        var builder = SharpLinkNode.CreateBuilder().UseLimits(limits).DialPipe("healthy", pipe)
            .Dial("probe", () => new RollbackDialer(() => default)).AllowAnonymous("healthy", "probe");
        if (incoming)
            builder.Listen("wire", _ => ValueTask.FromResult<IServerTransportListener>(new SingleConnectionListener(transport)));
        else builder.Dial("wire", () => new SingleConnectionClientFactory(transport));
        builder.Authenticate("wire", SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            reason == "auth" ? SharpLinkAuthenticationResult.Reject() :
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer")))));
        if (reason == "inventory")
            builder.AllowCoordinatedPromotion("wire", (_, _, _) => ValueTask.FromResult<RpcRollout?>(null));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var node = builder.Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));

        // Exercise a supervised dial's exact admission boundary without a retry worker.
        var pool = incoming ? null : new TargetPool(limits);
        var opening = incoming ? null : node.OpenSessionAsync("wire", pool, ct);
        var expected = reason switch
        {
            "auth" => SharpLinkErrorCode.AuthenticationRejected,
            "bind" => SharpLinkErrorCode.NotFound,
            _ => SharpLinkErrorCode.RouteRetired
        };
        try
        {
            await AskForRejectedHandshakeAsync(wire, node, incoming, reason);
            var held = await output.Reader.ReadAsync(ct);
            try
            {
                // Do not advance past the rejection until another session has published.
                // The first connection must still count even when its flush later fails.
                CheckRejectionFrame(held.Buffer.ToArray(), incoming, reason, expected);
                Check(!transport.Closing.Task.IsCompleted && node.RegisteredSessionCount == 0 &&
                    (pool == null || pool.Statistics is { ActiveDials: 0, PeakConcurrentDials: 1 }),
                    "A rejected handshake still counted as dialing or escaped its blocked flush.");
                await using var live = await node.OpenSessionAsync("healthy", ct);
                await RefuseAsync();
                Check(live.IsActive && !transport.Closing.Task.IsCompleted &&
                    node.AdmissionRejections is { Handshake: 0, Session: 1 },
                    "A blocked rejection did not retain exactly one physical connection.");
                if (fail)
                {
                    output.Writer.CancelPendingFlush();
                    await transport.Closing.Task.WaitAsync(ct);
                }
            }
            finally { output.Reader.AdvanceTo(held.Buffer.End); }

            await transport.Closing.Task.WaitAsync(ct);
            await using var next = await node.OpenSessionAsync("healthy", ct);
            await RefuseAsync();
            Check(next.IsActive && node.AdmissionRejections is { Handshake: 0, Session: 2 } &&
                Volatile.Read(ref Handshakes(node)) == 0 && (pool == null || pool.Statistics.ActiveDials == 0),
                "The outer cleanup returned a second handshake permit or dropped the connection early.");
        }
        finally
        {
            transport.Release.TrySetResult();
            if (opening != null)
            {
                if (fail) await ExpectAsync<IOException>(() => opening.WaitAsync(ct), e => ReferenceEquals(e, transport.Cleanup));
                else await ExpectAsync<SharpLinkException>(() => opening.WaitAsync(ct), e => e.Code == expected);
            }
        }

        // The listener owns its worker. Wait for its final accounting before reusing both slots.
        while (Volatile.Read(ref Discarding(node)) != 0) await Task.Delay(1, ct);
        await using var a = await node.OpenSessionAsync("healthy", ct);
        await using var b = await node.OpenSessionAsync("healthy", ct);
        await RefuseAsync();
        Check(a.IsActive && b.IsActive && transport.Disposals == 1 && Volatile.Read(ref Handshakes(node)) == 0 &&
            node.AdmissionRejections is { Handshake: 0, Session: 3 }, "Rejection cleanup changed permanent capacity.");

        Task RefuseAsync() => ExpectAsync<SharpLinkException>(() => node.OpenSessionAsync("probe", ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handshakes")]
        static extern ref int Handshakes(SharpLinkNode node);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_discardingConnections")]
        static extern ref int Discarding(SharpLinkNode node);
    }

    private static async Task AskForRejectedHandshakeAsync(WirePeer wire, SharpLinkNode node, bool incoming, string reason)
    {
        byte remote = incoming ? (byte)0 : (byte)1;
        byte[] hello = [.. WireHello(reason == "inventory" ? (byte)7 : (byte)3), 1, 0, 0, 0, 0, 0];
        if (!incoming) (await wire.ReadAsync(0, 0, 0)).End(hello);
        await wire.WriteAsync(remote, 0, 0, hello);
        if (reason == "auth") return;
        if (incoming) (await wire.ReadAsync(1, 0, 0)).End(hello);
        else (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);

        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        if (reason == "bind")
            await wire.WriteAsync(2, remote, 1, WireView(contract.ContractId, contract.Methods[0]));
        else
            await wire.QueryAsync(remote, 0, 13, [.. Guid.NewGuid().ToByteArray(), .. node.PublisherEpoch.ToByteArray(),
                .. Guid.NewGuid().ToByteArray(), .. I64(2), .. I32(1), .. I64(contract.ContractId), .. I64(1)]);
    }

    private static void CheckRejectionFrame(byte[] bytes, bool incoming, string reason, SharpLinkErrorCode expected)
    {
        byte remote = incoming ? (byte)0 : (byte)1;
        byte[] status = [.. I32((int)expected), 0, 0, 0, 0];
        byte[] reply = reason switch
        {
            "auth" => [0x8B, 16, (byte)(1 - remote), 0, .. I32(14), .. I64(0), 4, 0, .. I32(8), .. status],
            "bind" => [0x8B, 3, remote, 1, .. I32(8), .. I64(1), .. status],
            _ => [0x8B, 16, remote, 0, .. I32(14), .. I64(0), 13, 0, .. I32(8), .. status]
        };
        Check(bytes.AsSpan().SequenceEqual(reply), $"Unexpected rejection frame {Convert.ToHexString(bytes)}.");
    }
}
