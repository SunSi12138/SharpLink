namespace SharpLink.Client;

internal static class EndpointSelectionKernel
{
    /// <summary>Capture under the owner gate, then publish as one immutable ready generation.</summary>
    internal static ClientConnection[] CaptureReadyConnections(HashSet<ClientConnection> owned)
    {
        if (owned.Count == 0)
            return [];

        var snapshot = new ClientConnection[owned.Count];
        var index = 0;
        foreach (var connection in owned)
            if (connection.CanAcceptCalls)
                snapshot[index++] = connection;
        if (index != snapshot.Length)
            Array.Resize(ref snapshot, index);
        return snapshot;
    }

    // A planned refresh source can retain physical capacity after losing call eligibility.
    internal static int CountNonRetiringConnections(HashSet<ClientConnection> owned)
    {
        var count = 0;
        foreach (var connection in owned)
            if (connection.State == ClientConnectionState.Ready)
                count++;
        return count;
    }

    internal static int CountActiveCalls(ClientConnection[] connections)
    {
        var count = 0;
        for (var index = 0; index < connections.Length; index++)
            count += connections[index].ActiveCallCount;
        return count;
    }

    internal static int SelectByNormalizedLoad(int first, ClientConnection[] left, int second, ClientConnection[] right)
    {
        // Endpoint membership can outlive the ready arrays. Use one array per load ratio.
        // If both drained, let the reservation loop miss and exclude the first draw.
        if (right.Length == 0)
            return first;
        if (left.Length == 0)
            return second;
        return CompareNormalizedLoad(CountActiveCalls(left), left.Length, CountActiveCalls(right), right.Length) <= 0
            ? first
            : second;
    }

    public static int CompareNormalizedLoad(
        int firstActiveCalls,
        int firstReadyConnections,
        int secondActiveCalls,
        int secondReadyConnections)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstActiveCalls);
        ArgumentOutOfRangeException.ThrowIfNegative(secondActiveCalls);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(firstReadyConnections);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(secondReadyConnections);
        var first = (long)firstActiveCalls * secondReadyConnections;
        var second = (long)secondActiveCalls * firstReadyConnections;
        return first.CompareTo(second);
    }

    public static int SelectRandomIndex(int length, ulong excluded, int availableCount, int target)
    {
        if (availableCount <= 0 || target < 0 || target >= availableCount)
            return -1;
        if (excluded == 0)
            return target < length ? target : -1;
        for (var index = 0; index < length; index++)
        {
            if ((excluded & (1UL << index)) != 0)
                continue;
            if (target-- == 0)
                return index;
        }
        return -1;
    }

    public static int SelectRoundRobinIndex(ref int cursor, int length, ulong excluded)
    {
        var start = unchecked((uint)Interlocked.Increment(ref cursor));
        for (var offset = 0; offset < length; offset++)
        {
            var index = (int)((start + (uint)offset) % (uint)length);
            if ((excluded & (1UL << index)) == 0)
                return index;
        }
        return -1;
    }

    public static ClientConnection? SelectConnection(ClientConnection[] connections, bool reserveCall = true,
        SharpLinkClient.PreparedBindingSite? prepared = null)
    {
        ArgumentNullException.ThrowIfNull(connections);
        if (connections.Length == 0)
            return null;
        if (connections.Length == 1)
            return SelectEligible(connections[0], reserveCall, prepared);

        var first = Random.Shared.Next(connections.Length);
        var second = Random.Shared.Next(connections.Length - 1);
        if (second >= first)
            second++;
        var selected = SelectLeastLoaded(connections, first, second);
        if (SelectEligible(selected, reserveCall, prepared) is { } admittedSelected)
            return admittedSelected;

        for (var index = 0; index < connections.Length; index++)
        {
            var candidate = connections[index];
            if (!ReferenceEquals(candidate, selected) &&
                SelectEligible(candidate, reserveCall, prepared) is { } admittedCandidate)
            {
                return admittedCandidate;
            }
        }
        return null;
    }

    private static ClientConnection? SelectEligible(ClientConnection connection, bool reserveCall,
        SharpLinkClient.PreparedBindingSite? prepared)
    {
        if (prepared is not null)
            return prepared.Find(connection) is not null && connection.TryReserveExactCallAdmission() ? connection : null;
        if (!reserveCall)
            return connection.CanAcceptCalls ? connection : null;
        return connection.TryReserveCallAdmission(out var admitted) ? admitted : null;
    }

    public static ClientConnection SelectLeastLoaded(
        ClientConnection[] connections,
        int first,
        int second)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentOutOfRangeException.ThrowIfNegative(first);
        ArgumentOutOfRangeException.ThrowIfNegative(second);
        if ((uint)first >= (uint)connections.Length || (uint)second >= (uint)connections.Length)
            throw new ArgumentOutOfRangeException(nameof(first));
        var firstConnection = connections[first];
        var secondConnection = connections[second];
        return firstConnection.ActiveCallCount <= secondConnection.ActiveCallCount
            ? firstConnection
            : secondConnection;
    }
}
