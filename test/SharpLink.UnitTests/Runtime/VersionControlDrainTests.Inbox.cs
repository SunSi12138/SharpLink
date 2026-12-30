using System.Reflection;
using System.Threading.Channels;

namespace SharpLink.UnitTests.Runtime;

public sealed partial class VersionControlDrainTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task InboxRetirementSurvivesShutdownBeforeReadContinuation(bool delivered, bool terminal)
    {
        await using var session = Start(new TestTransportConnection());
        var inbox = new HeldInbox(session);
        var pending = delivered
            ? session.ReadVersionCoordinationAsync(Change, VersionCoordinationPhase.Propose, default).AsTask()
            : session.ReadVersionCoordinationAsync(default).AsTask();
        try
        {
            Ensure(!pending.IsCompleted);
            if (delivered)
            {
                Ensure(Deliver(session, new(VersionCoordinationPhase.Propose, Change)) is null);
                await inbox.Suspended.Task.WaitAsync(Guard);
            }
            session.MarkDraining();
            await inbox.Suspended.Task.WaitAsync(Guard);
            session.BeginShutdown();
            if (terminal)
                await session.DisposeAsync();
            Ensure(session.ProtocolPhase == (terminal ? RpcSessionProtocolPhase.Terminal : RpcSessionProtocolPhase.Stopping));
            Ensure(!pending.IsCompleted);
        }
        finally { inbox.Resume.TrySetResult(); }
        await ExpectUnavailable(pending);
    }

    [Test]
    public async Task InboxRetirementPreservesCanceledReadBudget()
    {
        await using var session = Start(new TestTransportConnection());
        using var budget = new CancellationTokenSource();
        var inbox = new HeldInbox(session);
        var pending = session.ReadVersionCoordinationAsync(budget.Token).AsTask();
        try
        {
            session.MarkDraining();
            await inbox.Suspended.Task.WaitAsync(Guard);
            budget.Cancel();
            session.BeginShutdown();
        }
        finally { inbox.Resume.TrySetResult(); }
        try { await pending.WaitAsync(Guard); }
        catch (OperationCanceledException error) when (error.CancellationToken == budget.Token) { return; }
        throw new InvalidOperationException("The suspended read lost its canceled budget.");
    }

    [Test]
    public async Task InboxRetirementPreservesPublishedProtocolFault()
    {
        await using var session = Start(new TestTransportConnection());
        var inbox = new HeldInbox(session);
        var pending = session.ReadVersionCoordinationAsync(default).AsTask();
        var fault = RpcSession.InvalidContractBindingFrame("Invalid peer frame during retirement.");
        try
        {
            session.MarkDraining();
            await inbox.Suspended.Task.WaitAsync(Guard);
            session.NotifyDisconnected(fault);
        }
        finally { inbox.Resume.TrySetResult(); }
        try { await pending.WaitAsync(Guard); }
        catch (SharpLinkException error) when (ReferenceEquals(error, fault)) { return; }
        throw new InvalidOperationException("The suspended read lost the peer's protocol fault.");
    }

    [Test]
    public async Task InboxRetirementStillValidatesDeliveredIdentity()
    {
        await using var session = Start(new TestTransportConnection());
        var inbox = new HeldInbox(session);
        var pending = session.ReadVersionCoordinationAsync(Change, VersionCoordinationPhase.Propose, default).AsTask();
        try
        {
            Ensure(Deliver(session, new(VersionCoordinationPhase.Propose, Change with { Id = Change.Id + 1 })) is null);
            await inbox.Suspended.Task.WaitAsync(Guard);
            session.MarkDraining();
            session.BeginShutdown();
        }
        finally { inbox.Resume.TrySetResult(); }
        try { await pending.WaitAsync(Guard); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation &&
            error.Message.Contains("Unexpected phase or identity", StringComparison.Ordinal))
        { return; }
        throw new InvalidOperationException("The suspended read accepted a different transition.");
    }

    // Hold only the continuation after the real inbox has delivered a message
    // or completed the pending read. No dependence on thread pool scheduling.
    private sealed class HeldInbox : Channel<VersionCoordinationMessage>
    {
        internal readonly TaskCompletionSource Suspended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal HeldInbox(RpcSession session)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var original = (Channel<VersionCoordinationMessage>)typeof(RpcSession)
                .GetMethod("GetVersionCoordinationInbox", flags)!.Invoke(session, null)!;
            Reader = new HeldReader(original.Reader, this);
            Writer = original.Writer;
            typeof(RpcSession).GetField("_versionCoordinationInbox", flags)!.SetValue(session, this);
        }
    }

    private sealed class HeldReader(ChannelReader<VersionCoordinationMessage> inner, HeldInbox inbox)
        : ChannelReader<VersionCoordinationMessage>
    {
        public override Task Completion => inner.Completion;
        public override bool TryRead(out VersionCoordinationMessage item) => inner.TryRead(out item);
        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
            => inner.WaitToReadAsync(cancellationToken);

        public override async ValueTask<VersionCoordinationMessage> ReadAsync(CancellationToken cancellationToken = default)
        {
            try { return await inner.ReadAsync(cancellationToken).ConfigureAwait(false); }
            finally
            {
                inbox.Suspended.TrySetResult();
                await inbox.Resume.Task.ConfigureAwait(false);
            }
        }
    }
}
