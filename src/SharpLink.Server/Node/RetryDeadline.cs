namespace SharpLink;

// Timer delivery is not a timestamp. A retryable call may have no physical
// timer when the original caller cancels. Sample the monotonic clocks once
// at cancellation, without arming a timer or changing a parent's projection.
internal sealed class RetryDeadline(RpcDeadline deadline, TimeProvider clock)
{
    internal bool Expired()
    {
        try
        {
            var limit = deadline;
            var source = clock;
            while (true)
            {
                if (limit.Source is not ForeignParentDeadline parent) return limit.IsExpired(source);
                if (parent.Current(limit).IsExpired(source)) return true;
                var ancestor = parent.Parent;
                if (!ancestor.Deadline.HasValue || ancestor.Clock == null) return false;
                limit = ancestor.Deadline;
                source = ancestor.Clock;
            }
        }
        catch (Exception)
        {
            // A failed sample cannot prove expiry or prevent cancellation.
            return false;
        }
    }
}
