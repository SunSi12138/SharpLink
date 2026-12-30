using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace PeerRpc;

[RpcContract, SharpLinkDiscoverable]
public interface IHub : IService
{
    ValueTask<string> ReportAsync(CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
}

[RpcContract, SharpLinkDiscoverable]
public interface ISensor : IService
{
    IAsyncEnumerable<int> ReadAsync(CancellationToken cancellationToken,
        SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default);
}

internal sealed class Hub : IHub
{
    internal ISharpLinkPeerRegistry? Peers { get; set; }

    public async ValueTask<string> ReportAsync(
        CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
    {
        var device = SharpLinkAuthorization.RequireScope(call, "report");
        var batch = call.Metadata?.FirstOrDefault(entry => entry.Key == "batch").Value;
        if (call.SessionId is null || Peers is null ||
            !Peers.TryGetSessionById(call.SessionId, out var peer) || peer is null)
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Caller is no longer connected.");

        // Even with multiple sessions for this device, use the caller's exact connection.
        var sensor = peer.GetProxy<ISensor>();
        var readings = new List<int>();
        await foreach (var value in sensor.ReadAsync(cancellationToken, call.ParentDeadline))
            readings.Add(value);
        return $"{device.Subject} {batch} {string.Join(",", readings)}";
    }
}

internal sealed class Sensor : ISensor
{
    public async IAsyncEnumerable<int> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken,
        SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default)
    {
        SharpLinkAuthorization.RequireScope(call, "read");
        for (var value = 21; value <= 23; value++)
        {
            await Task.Delay(10, cancellationToken);
            yield return value;
        }
    }
}
