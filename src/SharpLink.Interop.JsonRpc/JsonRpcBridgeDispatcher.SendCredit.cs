using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    // Each slot has one producer. Reservations let it encode and queue an
    // item, but only the session writer can spend a peer's grant. An item
    // still waiting for that writer counts against the negotiated window.
    internal sealed class SendCredit(int initial, int window) : IDisposable
    {
        private readonly SemaphoreSlim _available = new(initial, window);
        private int _unspent = initial;

        internal bool TryReserve() => _available.Wait(0);
        internal Task ReserveAsync(CancellationToken token) => _available.WaitAsync(token);

        internal void Grant(int count)
        {
            while (true)
            {
                var current = Volatile.Read(ref _unspent);
                if (count <= 0 || count > window - current) throw Invalid();
                if (Interlocked.CompareExchange(ref _unspent, current + count, current) == current) break;
            }
            _available.Release(count);
        }

        // The peer can consume and return credit while a write is still
        // flushing. A failed transport write closes the session without replay.
        internal void Spend()
        {
            var remaining = Interlocked.Decrement(ref _unspent);
            System.Diagnostics.Debug.Assert(remaining >= 0);
        }

        public void Dispose() => _available.Dispose();
    }
}
