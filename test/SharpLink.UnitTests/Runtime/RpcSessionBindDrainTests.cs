using System.IO.Pipelines;
using GatePipeWriter = SharpLink.UnitTests.Runtime.BackpressuredSendOwnershipTests.GatePipeWriter;

namespace SharpLink.UnitTests.Runtime;

public sealed class RpcSessionBindDrainTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments("before")]
    [Arguments("after")]
    [Arguments("missing")]
    public async Task DrainingRetiresBothTheFlushingBindAndQueuedPreparation(string reply)
    {
        var clock = new ManualTimeProvider();
        using var context = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        var output = new Pipe();
        var gate = new GatePipeWriter(output.Writer);
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "flushing-bind", PipeReader.Create(Stream.Null), gate, RpcSessionTestFixture.ClientOptions(context));
        var ack = Receipt();
        var bind = Declaration(ack);
        try
        {
            var active = session.PrepareContractBindingAsync(bind, default, queuePreparation: true);
            await gate.FirstFlushEntered.Task.WaitAsync(Limit);
            var queued = session.PrepareContractBindingAsync(bind with { Contract = 42 }, default, queuePreparation: true);
            Require(!active.IsCompleted && !queued.IsCompleted && session.ContractBindOperationForDiagnostics == 1);
            if (reply == "before")
                Deliver(session, 1, ack);

            // Even a decoded reply cannot publish its grant after the drain cut.
            session.MarkDraining();
            session.MarkDraining();
            await Unavailable(active);
            await Unavailable(queued);
            await Unavailable(session.PrepareContractBindingAsync(bind, default));
            Require(session.QueuedSendBytes > 0 && clock.ActiveTimerCount == 0);
            clock.Advance(RpcSession.ContractBindingTimeout + TimeSpan.FromSeconds(1));
            if (reply == "after")
                Deliver(session, 1, ack);
            if (reply != "missing")
                Reject(session, 1, ack);
            Require(session.ContractBindOperationForDiagnostics == 1 && session.PreparedBindingCount == 0);
            Require(!session.HasVersionSessionAuthority(ack.Authority));
        }
        finally { gate.Release(); }
        await session.FlushSendQueueAsync().AsTask().WaitAsync(Limit);
        Require(session.IsConnected && session.IsDraining && session.QueuedSendBytes == 0);
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task DrainingBindAckMustMatchTheExactOutstandingDeclarationAndAuthorityOnce()
    {
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "late-bind", PipeReader.Create(Stream.Null), output.Writer, RpcSessionTestFixture.ClientOptions());
        var ack = Receipt();
        session.InstallHandshakeBindings([ack with
        {
            Contract = 99, BindingId = ContractBindingWire.BindingId(2, 1),
            Routes = [new(42, RpcRouteId.Pack(2, 1))]
        }]);
        var active = session.PrepareContractBindingAsync(Declaration(ack), default);
        await session.FlushSendQueueAsync().AsTask().WaitAsync(Limit);
        session.MarkDraining();
        await Unavailable(active);

        Reject(session, 2, ack);
        Reject(session, 1, ack with { Contract = 77 });
        Reject(session, 1, ack with { Hash = new(31, 32) });
        Reject(session, 1, ack with { Target = new(Guid.NewGuid(), 1) });
        Reject(session, 1, ack with { Authority = ack.Authority with { PhysicalSession = Guid.NewGuid() } });
        Reject(session, 1, ack with { Routes = [new(42, RpcRouteId.Pack(1, 1))] });
        Deliver(session, 1, ack);
        Reject(session, 1, ack);
        Require(session.IsConnected && session.PreparedBindingCount == 1 &&
            session.HasPreparedBinding(99, ContractBindingWire.BindingId(2, 1)));
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task DrainingWithoutAnOutstandingBindDoesNotAdmitReplies()
    {
        var ack = Receipt();
        await using var client = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "unsolicited-bind", PipeReader.Create(Stream.Null), PipeWriter.Create(Stream.Null),
            RpcSessionTestFixture.ClientOptions());
        await using var server = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "wrong-role-bind", PipeReader.Create(Stream.Null), PipeWriter.Create(Stream.Null),
            RpcSessionTestFixture.ServerOptions());
        client.MarkDraining();
        server.MarkDraining();
        Reject(client, 1, ack);
        Reject(server, 1, ack);
    }

    private static ContractBindAck Receipt() => new(ContractBindStatus.Bound, 41, new(1, 2),
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), ContractBindingWire.BindingId(1, 1),
        new(Guid.NewGuid(), 1), [new(11, RpcRouteId.Pack(1, 1))]);

    private static ContractBind Declaration(ContractBindAck ack) =>
        new(ack.Contract, ack.Hash, ack.Target) { Methods = [new(11, 12)] };

    private static void Deliver(RpcSession session, ulong operation, ContractBindAck ack)
    {
        using var payload = new PooledByteBufferWriter();
        ContractBindingWire.WriteAck(payload, ack);
        session.EnsureInboundFrameAllowed(ContractBindingWire.BindAck);
        session.OnContractBindAck(operation, new ReadOnlySequence<byte>(payload.WrittenMemory));
    }

    private static void Reject(RpcSession session, ulong operation, ContractBindAck ack)
    {
        try { Deliver(session, operation, ack); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation) { return; }
        throw new InvalidOperationException("A mismatched Bind acknowledgement was accepted.");
    }

    private static async Task Unavailable(Task operation)
    {
        try { await operation.WaitAsync(Limit); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { return; }
        throw new InvalidOperationException("A retiring connection unexpectedly granted a binding.");
    }

    private static void Require(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? check = null)
    {
        if (!condition)
            throw new InvalidOperationException(check);
    }
}
