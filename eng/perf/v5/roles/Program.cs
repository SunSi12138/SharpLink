using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.RoleProbe;

[RpcContract]
public interface ICheck : IService
{
    ValueTask<int> Echo(int value, CancellationToken token);
}

[RpcService]
public sealed class Check : ICheck
{
    internal int Calls;

    public ValueTask<int> Echo(int value, CancellationToken token)
    {
        if (Interlocked.Increment(ref Calls) != value) throw new InvalidDataException("Unexpected request sequence.");
        return ValueTask.FromResult(value);
    }
}

// Only the temporary source export made by run.py has the private constructor counters.
// No runtime listener, generated proxy hook or retained object registry is needed.
internal static class Program
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static Dictionary<string, int> Constructors()
    {
        Type[] types =
        [
            typeof(SharpLinkNodeBuilder), typeof(SharpLinkNode), typeof(PeerSession),
            typeof(PeerSession).GetNestedType("InboundDirection", BindingFlags.NonPublic)!,
            typeof(Runtime.SharpLinkRuntimeContextBuilder), typeof(Runtime.SharpLinkRuntimeContext),
            typeof(Runtime.SharpLinkRuntimeContext).Assembly.GetType("SharpLink.Runtime.ReversePeerTransport", true)!,
            typeof(Client.SharpLinkClientBuilder), typeof(Server.SharpLinkServerBuilder)
        ];
        return types.ToDictionary(t => t.Name, t =>
        {
            if (t.GetConstructors(Instance | BindingFlags.Public).Length != 1)
                throw new InvalidOperationException($"Recheck constructor instrumentation for {t}.");
            var field = t.GetField("RoleProbeCreated", BindingFlags.Static | BindingFlags.NonPublic);
            return (int)(field?.GetValue(null) ?? throw new InvalidOperationException($"Missing counter on {t}."));
        });
    }

    private static object Resources()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var heap = GC.GetGCMemoryInfo();
        using var process = Process.GetCurrentProcess();
        return new
        {
            ticks = Stopwatch.GetTimestamp(), rss = process.WorkingSet64, handles = process.HandleCount,
            heap = heap.HeapSizeBytes, fragmented = heap.FragmentedBytes, allocated = GC.GetTotalAllocatedBytes(true),
            constructors = Constructors()
        };
    }

    private static object? Field(PeerSession peer, string name) =>
        (typeof(PeerSession).GetField(name, Instance) ?? throw new MissingFieldException(name)).GetValue(peer);

    private static object Identities(SharpLinkNode node, IReadOnlyList<PeerSession> peers)
    {
        var owners = peers.Select(p => (SharpLinkNode)Field(p, "_node")!).ToArray();
        var transports = peers.Select(p => Field(p, "_transport")).ToArray();
        var inbound = peers.Select(p => Field(p, "_inbound")).OfType<object>().ToArray();
        return new
        {
            sessions = peers.Distinct(ReferenceEqualityComparer.Instance).Count(),
            ids = peers.Select(p => p.SessionId).Distinct(StringComparer.Ordinal).Count(),
            owners = owners.Distinct(ReferenceEqualityComparer.Instance).Count(),
            contexts = owners.Select(n => n.RuntimeContext).Distinct(ReferenceEqualityComparer.Instance).Count(),
            attached = owners.Count(n => ReferenceEquals(n, node) && ReferenceEquals(n.RuntimeContext, node.RuntimeContext)),
            sockets = transports.Count(t => t?.GetType().FullName == "SharpLink.Runtime.SocketTransportConnection"),
            transports = transports.Distinct(ReferenceEqualityComparer.Instance).Count(),
            writers = peers.Select(p => Field(p, "_writer")).OfType<object>().Distinct(ReferenceEqualityComparer.Instance).Count(),
            inbound = inbound.Distinct(ReferenceEqualityComparer.Instance).Count(),
            dialers = peers.Count(p => p.TransportRole == PeerTransportRole.Dialer),
            invoke = peers.Count(p => p.CanInvoke), receive = peers.Count(p => p.CanReceive),
            active = peers.Count(p => p.IsActive)
        };
    }

    private static int Registered(SharpLinkNode node) =>
        (int)typeof(SharpLinkNode).GetProperty("RegisteredSessionCount", Instance)!.GetValue(node)!;

    private static async Task WaitFor(string message, CancellationToken ct)
    {
        if (await Console.In.ReadLineAsync(ct) != message) throw new InvalidDataException($"Expected {message}.");
    }

    private static async Task<(object Report, WeakReference[] References)> Exercise(
        string mode, int count, int port, CancellationToken ct)
    {
        var listener = port == 0;
        var builder = SharpLinkNode.CreateBuilder().UseLimits(new NodeLimits { MaxSessions = count }).AllowAnonymous("tcp");
        if (listener) builder.ListenTcp("tcp", IPAddress.Loopback, 0);
        else
        {
            builder.DialTcp("tcp", "127.0.0.1", port);
            if (mode == "outbound") builder.OutboundOnly("tcp");
        }
        var node = builder.Build();
        var echo = new Check();
        var replies = 0;
        object before, live, identities;
        long start, finish;
        IReadOnlyList<PeerSession> peers;
        await using (node)
        {
            await using var service = listener ? await node.CreateServiceAsync<ICheck>(echo, Expose.On("tcp"), ct) : null;
            await node.StartAsync(ct);
            if (listener) port = ((IPEndPoint)node.GetLocalEndPoint("tcp")!).Port;
            before = Resources();
            Console.WriteLine(port);
            await WaitFor("start", ct);
            start = Stopwatch.GetTimestamp();
            if (listener) await WaitFor("sample", ct);
            else
            {
                for (int i = 1; i <= count; ++i)
                {
                    var peer = await node.OpenSessionAsync("tcp", ct);
                    if (await peer.GetProxy<ICheck>().Echo(i, ct) != i) throw new InvalidDataException("Incorrect echo.");
                    replies++;
                }
                Console.WriteLine("verified");
                await WaitFor("sample", ct);
            }
            finish = Stopwatch.GetTimestamp();
            // Sample before the identity sets or weak references are allocated.
            live = Resources();
            peers = node.Peers.Sessions;
            identities = Identities(node, peers);
            if (Registered(node) != count) throw new InvalidDataException("Incomplete physical session set.");
            Console.WriteLine("held");
            await WaitFor("stop", ct);
            await node.StopAsync(TimeSpan.FromSeconds(30), ct);
        }
        var completion = typeof(PeerSession).GetProperty("Completion", Instance)!;
        var report = new
        {
            port, start, finish, before, live, identities, requests = echo.Calls, replies,
            closed = peers.Count(p => p.State == PeerSessionState.Closed),
            joined = peers.Count(p => ((Task)completion.GetValue(p)!).IsCompletedSuccessfully),
            registered = Registered(node), stopped = node.State == NodeState.Stopped,
            active = node.AdmissionSnapshot.Active, queued = node.AdmissionSnapshot.Queued
        };
        return (report, peers.Select(p => new WeakReference(p)).ToArray());
    }

    private static async Task Main(string[] args)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        string mode = args[0];
        int count = int.Parse(args[1]), port = int.Parse(args[2]);
        var initial = Constructors();
        var (report, references) = await Exercise(mode, count, port, timeout.Token);
        await Task.Delay(250, timeout.Token);
        var after = Resources();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode, count, side = port == 0 ? "listener" : "dialer", pid = Environment.ProcessId,
            runtime = Environment.Version.ToString(), frequency = Stopwatch.Frequency,
            cores = Environment.ProcessorCount, serverGc = System.Runtime.GCSettings.IsServerGC, initial, report, after,
            reachableSessions = references.Count(r => r.IsAlive)
        }));
    }
}
