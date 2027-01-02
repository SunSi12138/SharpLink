using System.Net;
using System.Text;
using System.Text.Json;
using SharpLink;
using SharpLink.Abstractions;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var ct = timeout.Token;
var config = JsonSerializer.Deserialize<Settings>(File.ReadAllText("settings.json"))!;
if (config.Group != "__GROUP__" || config.Group != ContractBuild.Group)
    throw new InvalidDataException("Mismatched deployment.");

string[] tenants = ["east", "west"];
bool listen = args.Length == 0;
var builder = SharpLinkNode.CreateBuilder();
foreach (var tenant in tenants)
{
    if (listen) builder.ListenTcp(tenant, IPAddress.Loopback, 0);
    else builder.DialTcp(tenant, "127.0.0.1", int.Parse(args[Array.IndexOf(tenants, tenant)]));

    // Synthetic labels only. Each direction verifies group, role and endpoint.
    byte[] Label(bool server) => Encoding.UTF8.GetBytes($"{config.Group}/{server}/{tenant}");
    byte[] expected = Label(!listen);
    var verify = SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
        request.Payload.Span.SequenceEqual(expected)
            ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", tenant, [config.Scope]))
            : SharpLinkAuthenticationResult.Reject()));
    var send = SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(Label(listen)));
    builder.Authenticate(tenant, verify, send);
}

var journal = new Journal();
await using var node = builder.Build();
await using var service = await node.CreateServiceAsync<IJournal>(journal, Expose.On(tenants).RequireScope(config.Scope), ct);
await node.StartAsync(ct);
if (!listen)
    foreach (string tenant in tenants) await node.OpenSessionAsync(tenant, ct);
var ports = listen ? tenants.Select(t => ((IPEndPoint)node.GetLocalEndPoint(t)!).Port).ToArray() : Array.Empty<int>();
Reply(new { config.Group, ports, runtime = $"net{Environment.Version.Major}.{Environment.Version.Minor}" });

// Keep the same identity proxies across the disconnect. A pinned proxy must never migrate.
var routes = tenants.ToDictionary(t => t, t => node.Peers.GetEndpoint("peer", t, config.Scope).GetProxy<IJournal>());
var observed = new HashSet<PeerSession>();
PeerSession? first = null;
IJournal? pinned = null;
while (await Console.In.ReadLineAsync(ct) is { } command)
{
    switch (command.Split(' '))
    {
        case ["sessions"]:
            while (node.Peers.Sessions.Count < 2) await Task.Delay(10, ct);
            var active = node.Peers.Sessions;
            if (active.Count != 2 || active.Any(p => !p.IsActive || !p.IsBidirectionalEnabled ||
                p.Authentication?.TenantId != p.EndpointName || p.PeerId != "peer"))
                throw new InvalidDataException("Invalid sessions.");
            observed.UnionWith(active);
            first ??= active.Single(p => p.EndpointName == "east");
            pinned ??= first.GetProxy<IJournal>();
            Reply(active.ToDictionary(p => p.EndpointName, p => p.SessionId));
            break;
        case ["call", var tenant, var id]:
            Reply(await routes[tenant].RecordAsync(int.Parse(id), ct));
            break;
        case ["drop"] when !listen:
            await first!.DisposeAsync();
            Reply("closed");
            break;
        case ["missing", var missingId]:
            while (first!.State != PeerSessionState.Closed) await Task.Delay(10, ct);
            if (node.Peers.Sessions.Single().EndpointName != "west")
                throw new InvalidDataException("Lost the other tenant.");
            await Reject(routes["east"], int.Parse(missingId));
            break;
        case ["reconnect"] when !listen:
            await node.OpenSessionAsync("east", ct);
            Reply("connected");
            break;
        case ["stale", var staleId]:
            await Reject(pinned!, int.Parse(staleId));
            break;
        case ["stop"]:
            await node.StopAsync(TimeSpan.FromSeconds(10), ct);
            if (node.State != NodeState.Stopped)
                throw new InvalidDataException("Stop did not finish.");
            // Stop initiates abort after the graceful exchange. Disposal owns
            // physical completion. A stopped node hides even lingering sessions
            // from the directory, so also check every observed object directly.
            int draining = observed.Count(p => p.State != PeerSessionState.Closed);
            await node.DisposeAsync().AsTask().WaitAsync(ct);
            var admission = node.AdmissionSnapshot;
            int open = observed.Count(p => p.State != PeerSessionState.Closed);
            int sessions = node.Peers.Sessions.Count;
            if (node.State != NodeState.Stopped || admission != default || sessions != 0 || open != 0)
                throw new InvalidDataException("Incomplete drain.");
            Reply(new
            {
                closed = observed.Count, entries = journal.Entries.ToArray(), draining,
                state = node.State.ToString(), active = admission.Active, queued = admission.Queued,
                partitions = admission.IdentityPartitions, dropped = admission.DroppedNotifications,
                sessions, open
            });
            return;
        default:
            throw new InvalidDataException("Unexpected command.");
    }
}
throw new EndOfStreamException();

async Task Reject(IJournal proxy, int id)
{
    try { await proxy.RecordAsync(id, ct); }
    catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable &&
                                           error is not RpcDeliveryException { OutcomeUnknown: true })
    {
        Reply("unavailable");
        return;
    }
    throw new InvalidDataException("Unexpected delivery.");
}

static void Reply(object value) => Console.WriteLine(JsonSerializer.Serialize(value));

internal sealed record Settings(string Group, string Scope);
