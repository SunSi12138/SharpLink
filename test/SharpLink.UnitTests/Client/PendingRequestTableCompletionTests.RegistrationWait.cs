using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public sealed partial class PendingRequestTableCompletionTests
{
    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public void InterruptedRegistrationWaitMustFinishTheClaimedCall(bool paged, bool shutdown)
    {
        var owner = new RecordingOwner();
        using var table = PendingRequestTableTestFixture.Create(2, owner);
        var first = paged ? table.Rent<int>(out _) : null;
        var target = paged ? 3L : 1L; // The dialer issues odd request IDs.
        var expectedCompletions = paged ? 2 : 1;
        var timeout = TimeSpan.FromSeconds(5);
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                if (shutdown)
                    table.Dispose();
                else
                {
                    var payload = new ReadOnlySequence<byte>(new byte[] { 42, 0, 0, 0 });
                    table.Dispatch(target, ref payload);
                }
            }
            catch (Exception error) { failure = error; }
        })
        { IsBackground = true };

        var delivered = false;
        void OnException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (Thread.CurrentThread == worker && args.Exception is ThreadInterruptedException)
                Volatile.Write(ref delivered, true);
        }

        // Hold registration immediately after slot publication. The claim must
        // survive interruption even though a retry can no longer find the slot.
        owner.Registering = () =>
        {
            worker.Start();
            if (SpinWait.SpinUntil(() => !table.Contains(target) &&
                (worker.ThreadState & ThreadState.WaitSleepJoin) != 0, timeout))
            {
                worker.Interrupt();
                SpinWait.SpinUntil(() => Volatile.Read(ref delivered), timeout);
            }
        };
        RpcRequestOperation<int> operation;
        AppDomain.CurrentDomain.FirstChanceException += OnException;
        try
        {
            operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out var id, owner);
            if (!worker.Join(timeout) || id != target || !delivered || failure is not ThreadInterruptedException)
                throw new InvalidOperationException("Expected an interrupted terminal claim.", failure);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= OnException; }

        table.Dispose();
        if (table.Count != 0 || table.ActiveCount != 0 || table.AttachedSlotCount != 0 ||
            owner.Observed != 1 || owner.References != 0 || owner.Completed != expectedCompletions)
            throw new InvalidOperationException("Interruption stranded a permit, observer or page.");
        if (first is not null)
            ExpectClosed(first);
        if (shutdown)
            ExpectClosed(operation);
        else if (!operation.AsValueTask().IsCompleted || operation.AsValueTask().GetAwaiter().GetResult() != 42)
            throw new InvalidOperationException("The claimed response did not reach its consumer.");

        static void ExpectClosed(RpcRequestOperation<int> operation)
        {
            var result = operation.AsValueTask();
            if (result.IsCompleted)
            {
                try { _ = result.GetAwaiter().GetResult(); }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ConnectionClosed) { return; }
            }
            throw new InvalidOperationException("The claimed shutdown did not reach its consumer.");
        }
    }
}
