namespace SharpLink.Server;

internal sealed partial class AdmissionRateState
{
    internal int RetainedFixedWaitersForTests => _fixedCounter!.RetainedWaitersForTests;

    internal Action? BeforeFixedWaiterRegistrationForTests
    {
        set => _fixedCounter!.BeforeWaiterRegistrationForTests = value;
    }

    private sealed partial class Counter
    {
        private AdmissionRateWaiterCache _idleAdmissionWaiters;

        internal Action? BeforeWaiterRegistrationForTests { get; set; }

        internal int RetainedWaitersForTests
        {
            get
            {
                lock (_gate)
                    return _idleAdmissionWaiters.Count;
            }
        }

        void IAdmissionRateWaiterCacheOwner.TryRetain(PooledAdmissionRateWaiter waiter)
        {
            if (!_gate.TryEnter())
                return;
            try
            {
                if (_disposed == 0)
                    _idleAdmissionWaiters.Retain(waiter);
            }
            finally
            {
                _gate.Exit();
            }
        }
    }
}
