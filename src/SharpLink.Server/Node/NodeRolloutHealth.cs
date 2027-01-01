namespace SharpLink;

/// <summary>Candidate failure policy for an independent session and contract binding.</summary>
public sealed record RpcRolloutHealthPolicy(int WindowSize = 20, int FailurePercent = 25);

/// <summary>Observes the candidate health window for one contract on one session.</summary>
public readonly record struct RpcRolloutHealth(int Completed, int Failed, bool Suspended);

internal sealed class RolloutWindow(RpcRollout rollout, string session, long contract)
{
    internal readonly RpcRollout Rollout = rollout;
    internal readonly (string Session, long Contract) Key = (session, contract);
    internal RpcRolloutHealth Current;

    internal void Complete(Exception? failure, CancellationToken token, bool expired)
    {
        if (expired || !token.IsCancellationRequested)
            Rollout.Owner.Node.RecordHealth(this, expired || failure != null);
    }
}

public sealed partial class RpcRollout
{
    internal readonly Dictionary<(string Session, long Contract), RolloutWindow> Windows = [];
    internal RpcRolloutHealthPolicy? Policy;

    internal static void ValidateHealthPolicy(RpcRolloutHealthPolicy? policy)
    {
        if (policy is { WindowSize: < 1 } or { FailurePercent: < 1 or > 100 })
            throw new ArgumentOutOfRangeException(nameof(policy));
    }

    /// <summary>Replaces the candidate policy and starts new sample windows. Null disables automatic suspension.</summary>
    public ValueTask<ChangeReceipt> UpdateHealthAsync(RpcRolloutHealthPolicy? policy, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
        => new(Owner.Node.UpdateHealth(this, expectedRevision ?? Revision, policy, cancellationToken));

    /// <summary>Attempts to replace the candidate health policy and reports expected rejections.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryUpdateHealthAsync(RpcRolloutHealthPolicy? policy, long? expectedRevision = null,
        CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => UpdateHealthAsync(policy, expectedRevision, cancellationToken));

    /// <summary>Returns completed attempt counts for a session and contract. Suspension only affects this binding.</summary>
    public RpcRolloutHealth GetHealth(string sessionId, long contractId)
        => Owner.Node.ReadHealth(this, sessionId, contractId);

    internal RolloutWindow? Sample(string sessionId, long contractId)
    {
        if (Policy == null) return null;
        if (!Windows.TryGetValue((sessionId, contractId), out var window))
            Windows.Add((sessionId, contractId), window = new(this, sessionId, contractId));
        return window;
    }
}

public sealed partial class SharpLinkNode
{
    internal ChangeReceipt UpdateHealth(RpcRollout rollout, long expected, RpcRolloutHealthPolicy? policy, CancellationToken token)
    {
        RpcRollout.ValidateHealthPolicy(policy);
        lock (_gate)
        {
            CheckMutable(token);
            var owner = rollout.Owner;
            if (owner.Rollout != rollout || owner.Version != expected) throw Conflict();
            rollout.Policy = policy;
            rollout.Windows.Clear();
            return Commit(owner, [], owner.Primary.Keys);
        }
    }

    internal RpcRolloutHealth ReadHealth(RpcRollout rollout, string sessionId, long contractId)
    {
        lock (_gate) return rollout.Windows.GetValueOrDefault((sessionId, contractId))?.Current ?? default;
    }

    internal void RecordHealth(RolloutWindow sample, bool failed)
    {
        lock (_gate)
        {
            var rollout = sample.Rollout;
            if (rollout.Owner.Rollout != rollout || rollout.Policy is not { } policy ||
                rollout.Windows.GetValueOrDefault(sample.Key) != sample || sample.Current.Suspended) return;
            var completed = sample.Current.Completed + 1;
            var failures = sample.Current.Failed + (failed ? 1 : 0);
            if (completed < policy.WindowSize)
            {
                sample.Current = new(completed, failures, false);
                return;
            }
            if (failures * 100L < policy.FailurePercent * (long)completed)
            {
                rollout.Windows.Remove(sample.Key);
                return;
            }
            sample.Current = new(completed, failures, true);
            if (_sessions.TryGetValue(sample.Key.Session, out var peer)) peer.Invalidate([sample.Key.Contract]);
        }
    }
}
