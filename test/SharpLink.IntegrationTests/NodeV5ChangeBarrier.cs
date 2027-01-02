using System.Runtime.ExceptionServices;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gate")]
    private static extern ref Lock NodeChangeGate(SharpLinkNode node);

    // For synchronous entry points whose first blocking operation is taking
    // the node gate. The dedicated thread must have entered the delegate
    // and parked before the gate owner runs the competing transition.
    // Neither delegate may wait for async cleanup. Await returned tasks outside.
    private static T AtNodeChangeGate<T>(SharpLinkNode node, Func<T> writer, Action interrupt)
    {
        var bound = TimeSpan.FromSeconds(10);
        var entered = false;
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                Volatile.Write(ref entered, true);
                result = writer();
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        }) { IsBackground = true };

        bool parked;
        try
        {
            lock (NodeChangeGate(node))
            {
                worker.Start();
                parked = SpinWait.SpinUntil(() => !worker.IsAlive ||
                    Volatile.Read(ref entered) && (worker.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                    bound) && worker.IsAlive;
                if (parked) interrupt();
            }
        }
        finally
        {
            Check(worker.Join(bound), "Writer did not leave the node gate after release.");
        }
        Check(parked, "Writer did not block at the expected node gate.");
        failure?.Throw();
        return result;
    }
}
