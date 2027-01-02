namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // The pinned calls identify the two singletons. All probes below start a
    // fresh native admission without a generation or a caller-selected bucket.
    private sealed class SelectionProbe(RpcRegistration owner, long counter, Counter primary,
        Counter candidate, CancellationToken ct)
    {
        private readonly RpcRollout _rollout = owner.Rollout!;
        private readonly Dictionary<long, ServiceGeneration> _primary = owner.Primary;
        private readonly Dictionary<long, ServiceGeneration> _staged = owner.Staged!;
        private const string Session = "affected";

        private async Task<RpcServiceCall<T>> Admit<T>(long id, string method, string session)
        {
            var descriptor = _primary[id].Contract.Methods.Single(m => m.Name == method);
            var lease = await owner.Node.AcquireAsync<T>(null, "api", null, session,
                id, descriptor.MethodId, generation: null, token: ct);
            NodeTelemetry.Lease(1);
            try
            {
                await lease.ActivateAsync(session);
                return lease;
            }
            catch { await lease.DisposeAsync(); throw; }
        }

        private async Task Call(string session, Counter expected, bool fail = false)
        {
            await using var call = await Admit<INodeV5Counter>(counter, nameof(INodeV5Counter.Add), session);
            Check(ReferenceEquals(call.Instance, expected), $"Default admission chose the wrong counter on {session}.");
            ChangeJournal.Current?.Step("selection", new
            {
                affected = session == Session,
                candidate = ReferenceEquals(call.Instance, candidate),
                fail
            });
            if (fail)
            {
                var failure = new InvalidOperationException("Candidate failed.");
                candidate.Nested = (_, _) => throw failure;
                try
                {
                    await ExpectAsync<InvalidOperationException>(() => call.Instance.Add(40, ct).AsTask(),
                        e => ReferenceEquals(e, failure));
                    call.CompleteHealth(failure, ct, expired: false);
                }
                finally { candidate.Nested = null; }
            }
            else
            {
                Check(await call.Instance.Add(40, ct) == (expected == primary ? 41 : 42),
                    "Default admission reached an unexpected activation.");
                call.CompleteHealth(null, ct, expired: false);
            }
        }

        private async Task CheckSibling(bool useCandidate)
        {
            if (_primary.Count == 1) return;
            var id = _primary.Keys.Single(key => key != counter);
            await using var flow = await Admit<IJsonFlow>(id, nameof(IJsonFlow.First), Session);
            // Both generated implementations are identical. Observe which
            // generation actually owns this input stream while it is leased.
            var selected = useCandidate ? _staged[id] : _primary[id];
            var other = useCandidate ? _primary[id] : _staged[id];
            Check(selected.Drain is { Calls: 1, Streams: 1 } && other.Drain is { Calls: 0, Streams: 0 } &&
                await flow.Instance.First(AsyncEnumerable.Empty<int>(), ct) == 0,
                "The sibling contract followed the counter's suspension or ignored the group weight.");
            ChangeJournal.Current?.Step("sibling", new
            {
                primary = _primary[id].Drain.Calls,
                candidate = _staged[id].Drain.Calls
            });
            flow.CompleteHealth(null, ct, expired: false);
        }

        internal async Task Suspend()
        {
            await Call(Session, candidate, fail: true);
            await CheckRoutes(null);
        }

        // A weight cut sends both sessions and contracts to primary. A policy
        // reset reopens just the suspended binding, with a fresh two-call window.
        internal async Task CheckRoutes(string? winner)
        {
            var reset = winner == "health";
            var weighted = winner == "weight";
            Check(_rollout.GetHealth(Session, counter) == (reset ? default : new RpcRolloutHealth(1, 1, true)),
                "The winning policy did not reset or retain the suspended window.");
            await Call(Session, reset ? candidate : primary);
            if (reset)
            {
                Check(_rollout.GetHealth(Session, counter) == new RpcRolloutHealth(1, 0, false),
                    "The first new success was not counted in a fresh window.");
                await Call(Session, candidate, fail: true);
                Check(_rollout.GetHealth(Session, counter) == new RpcRolloutHealth(2, 1, true),
                    "The replacement policy did not suspend at its new threshold.");
                await Call(Session, primary);
            }
            await Call("independent", weighted ? primary : candidate);
            await CheckSibling(!weighted);
            var health = _rollout.GetHealth(Session, counter);
            ChangeJournal.Current?.Step("health", new
            {
                _rollout.Owner.Weight,
                health.Completed,
                health.Failed,
                health.Suspended
            });
            var independent = reset ? new RpcRolloutHealth(1, 0, false) : default;
            Check(_rollout.GetHealth("independent", counter) == independent &&
                _primary.Keys.Where(key => key != counter).All(key => _rollout.GetHealth(Session, key) == independent) &&
                _rollout.GetHealth(Session, counter) == new RpcRolloutHealth(reset ? 2 : 1, 1, true),
                "Health samples escaped their session or contract.");
        }

        internal async Task CheckClosed()
        {
            await ExpectAsync<SharpLinkException>(async () =>
            {
                await using var unexpected = await Admit<INodeV5Counter>(counter, nameof(INodeV5Counter.Add), Session);
            }, e => e.Code == SharpLinkErrorCode.Unavailable);
            if (_primary.Count == 1) return;
            var id = _primary.Keys.Single(key => key != counter);
            await ExpectAsync<SharpLinkException>(async () =>
            {
                await using var unexpected = await Admit<IJsonFlow>(id, nameof(IJsonFlow.First), Session);
            }, e => e.Code == SharpLinkErrorCode.Unavailable);
        }
    }
}
