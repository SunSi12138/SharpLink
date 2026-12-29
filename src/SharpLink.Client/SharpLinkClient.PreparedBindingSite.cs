namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal sealed class PreparedBindingSite
    {
        // An interceptor may complete a local call without a prepared route. Remote dispatch may not.
        internal static PreparedBindingSite Unprepared { get; } = new();

        private readonly PreparedRoute? _single;
        private readonly PreparedRoute[]? _cohort;

        private PreparedBindingSite() { }

        // A cold call captures the receiver, not a task. Only a remote interceptor
        // continuation can start binding, under the original logical call budget.
        internal PreparedBindingSite(PreparedContractSite source) => AutoBind = source;
        internal PreparedContractSite? AutoBind { get; }

        internal bool HasLiveRoute()
        {
            if (_single is not null)
                return _single.TryGetReadyConnection(out var pinned) && pinned.CanAcceptCalls;
            if (_cohort is not null)
                foreach (var route in _cohort)
                    if (route.TryGetReadyConnection(out var peer) && peer.CanAcceptCalls)
                        return true;
            return false;
        }

        internal PreparedBindingSite(PreparedRoute single) => _single = single;
        internal PreparedBindingSite(PreparedRoute[] cohort) => _cohort = cohort;

        internal bool IsBalanced => _cohort is not null;
        internal WeakReference<PreparedGeneration>? SchemaPin => _single?.SchemaPin;
        internal ContractBindAck Ack => _single?.Ack ?? (_cohort is { Length: > 0 } cohort
            ? cohort[0].Ack : throw Unavailable());

        internal bool TryGetConnection(out ClientConnection connection)
        {
            connection = null!;
            return _single?.TryGetConnection(out connection) == true;
        }

        internal bool TryGetReadyPinnedConnection(out ClientConnection connection)
        {
            connection = null!;
            return _single?.TryGetReadyConnection(out connection) == true;
        }

        internal PreparedRoute? Find(ClientConnection connection) => Find(connection, out _);

        private PreparedRoute? Find(ClientConnection connection, out PreparedGeneration.Selection? selection)
        {
            if (_cohort is null)
            {
                selection = _single?.ReadReadySelectionOn(connection);
                return selection is not null ? _single : null;
            }
            foreach (var member in _cohort)
                if ((selection = member.ReadReadySelectionOn(connection)) is not null)
                    return member;
            selection = null;
            return null;
        }

        internal PreparedContractRoute RequireRoute(ClientConnection connection, long methodId = 0,
            SharpLinkMetadata? metadata = null)
        {
            _ = Find(connection, out var selection);
            return selection?.Select(methodId, metadata) ?? throw Unavailable();
        }

        internal bool ContainsReceipt(ClientConnection connection, ContractBindAck receipt)
            => _cohort is null ? _single?.MatchesReceipt(connection, receipt) == true
                : FindCohortReceipt(connection, receipt) >= 0;

        internal PreparedBindingSite? ResumeReceipt(
            ClientConnection connection, ContractBindAck receipt, PreparedRoute replacement)
        {
            if (_cohort is null)
                return _single?.MatchesReceipt(connection, receipt) == true ? new(replacement) : null;

            var index = FindCohortReceipt(connection, receipt);
            if (index < 0)
                return null;
            var cohort = (PreparedRoute[])_cohort.Clone();
            cohort[index] = replacement;
            return new(cohort);
        }

        internal PreparedBindingSite AppendApprovedMember(PreparedRoute route)
            => new([.. _cohort!, route]);

        internal bool ContainsConnection(ClientConnection connection)
        {
            foreach (var member in _cohort!)
                if (member.TryGetConnection(out var original) && ReferenceEquals(original, connection))
                    return true;
            return false;
        }

        internal void CopyCohortReceiptsTo(List<PreparedRoute> destination)
            => destination.AddRange(_cohort!);

        private int FindCohortReceipt(ClientConnection connection, ContractBindAck receipt)
        {
            var cohort = _cohort!;
            for (var i = 0; i < cohort.Length; i++)
                if (cohort[i].MatchesReceipt(connection, receipt))
                    return i;
            return -1;
        }

        internal bool CanSelectFrom(ClientConnection[] connections)
        {
            foreach (var connection in connections)
                if (connection.CanAcceptCalls && Find(connection) is not null)
                    return true;
            return false;
        }

        internal static SharpLinkException Unavailable()
            => new(SharpLinkErrorCode.Unavailable, "The private RPC site needs a current prepared Session.");
    }

    internal sealed class PreparedRoute(ClientConnection connection, PreparedContractRoute route, ContractBindAck ack)
    {
        // A prepared site is not an owner of a retired physical Session.
        private readonly WeakReference<ClientConnection> _connection = new(connection);
        private readonly WeakReference<PreparedGeneration> _route = new(route.Generation);
        internal WeakReference<PreparedGeneration> SchemaPin => _route;
        internal ContractBindAck Ack => _route.TryGetTarget(out var current) ? current.Primary.Acknowledgement : ack;

        internal bool TryGetConnection(out ClientConnection connection) => _connection.TryGetTarget(out connection!);
        internal bool TryGetReadyConnection(out ClientConnection connection)
            => TryGetConnection(out connection) && ReadOpenSelectionOn(connection) is not null;

        // During coordinated resume the old business gate is already closed.
        // Match the exact earlier publication even though it is no longer callable.
        internal bool MatchesReceipt(ClientConnection connection, ContractBindAck receipt)
            => Ack == receipt && _connection.TryGetTarget(out var original) && ReferenceEquals(original, connection);
        internal PreparedGeneration.Selection? ReadReadySelectionOn(ClientConnection connection)
            => _connection.TryGetTarget(out var original) && ReferenceEquals(original, connection)
                ? ReadOpenSelectionOn(connection) : null;

        internal bool IsReadyOn(ClientConnection connection) => ReadReadySelectionOn(connection) is not null;

        private PreparedGeneration.Selection? ReadOpenSelectionOn(ClientConnection connection)
            => _route.TryGetTarget(out var generation) ? generation.ReadOpenSelectionOn(connection.Session) : null;

    }
}
