namespace SharpLink;

public sealed partial class PeerSession
{
    // The dispatch joins the handler and the physical response receipt.
    // Its private lease slot can be reused. The call, its cancellation
    // source and any application-visible objects have independent lifetimes.
    private sealed class InboundDispatch : IThreadPoolWorkItem, IWriteCompletion
    {
        private readonly PeerSession _session;
        internal RpcServiceCall<object> Lease { get; private set; }
        private readonly Action _resumed;
        private PeerCall _call = null!;
        private InboundInvocation _request;
        private (long Contract, long Generation, bool Probe, TimeSpan Budget)? _admission;
        private ExecutionContext? _context;
        private ValueTask _execution;
        private int _holds;
        private bool _failed;

        internal InboundDispatch(PeerSession session)
        {
            _session = session;
            Lease = new(session._node);
            _resumed = Resume;
        }

        internal void DetachLease(RpcServiceCall<object> lease)
        {
            if (ReferenceEquals(Lease, lease)) Lease = new(_session._node);
        }

        internal void DeferAdmission(long contract, long generation, bool probe, TimeSpan budget)
            => _admission = (contract, generation, probe, budget);

        internal void Queue(PeerCall call, in InboundInvocation request)
        {
            _holds = 1;
            _call = call;
            _request = request;
            _context = ExecutionContext.Capture();
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        void IThreadPoolWorkItem.Execute()
        {
            var context = _context;
            if (context == null) Run();
            else ExecutionContext.Run(context, static state => ((InboundDispatch)state!).Run(), this);
        }

        private void Run()
        {
            // A non-empty request is scheduled once by the session reader.
            // Only the last writer hold may schedule a second cleanup turn.
            if (Volatile.Read(ref _holds) == 0)
            {
                Complete();
                return;
            }
            var request = _request;
            _request = default;
            if (_admission is { } target)
            {
                _admission = null;
                _execution = _session.StartInboundAdmission(_call, request, this, target);
            }
            else _execution = _session.ExecuteInboundAsync(_call, request, this);
            if (_execution.IsCompleted) Resume();
            else _execution.ConfigureAwait(false).GetAwaiter().OnCompleted(_resumed);
        }

        private void Resume()
        {
            var execution = _execution;
            _execution = default;
            try { execution.GetAwaiter().GetResult(); }
            catch (Exception) { _session.Abort(); }
            if (Interlocked.Decrement(ref _holds) == 0) Complete();
        }

        internal void SendResponse(PeerFrame response)
        {
            // Publish the physical hold before the writer can release it.
            // A synchronous rejection never transfers ownership.
            _holds = 2;
            try { _session._writer.SendResponse(response, this); }
            catch { _holds = 1; throw; }
        }

        void IWriteCompletion.Flushed(Exception? error)
        {
            _failed = error != null;
            if (Interlocked.Decrement(ref _holds) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        private void Complete()
        {
            if (_failed)
            {
                _failed = false;
                _session.Abort();
            }
            var call = _call;
            _call = null!;
            _context = null;
            // Remove publishes this dispatch for reuse. Keep the old call's
            // cleanup independent of any new request using the same dispatch.
            var session = _session;
            var inbound = session._inbound!;
            inbound.Remove(call.Id, this);
            try { call.Finish(); }
            catch (Exception error)
            {
                session.Abort();
                System.Diagnostics.Trace.TraceError("Inbound call cleanup failed: {0}", error);
            }
            finally { inbound.FinishCleanup(); }
        }
    }
}
