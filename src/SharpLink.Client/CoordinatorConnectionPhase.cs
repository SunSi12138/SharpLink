namespace SharpLink.Client;

// Tracks ownership of the explicit all-slot connect, slot mutation and drain.
// Ready records a successful connect batch; Degraded allows locally started children
// to converge independently. Neither is a claim about current per-slot readiness.
internal enum CoordinatorConnectionPhase
{
    Created,
    Connecting,
    Ready,
    Degraded,
    Draining,
    Stopped,
    Faulted
}
