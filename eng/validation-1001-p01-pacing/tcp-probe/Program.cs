using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

if (args.Length != 6 || args[0] != "external")
    throw new ArgumentException("external OFFERS PAUSE READY RECEIVER_TSV_GZ INFO");

if (RuntimeInformation.FrameworkDescription != ".NET 10.0.15")
    throw new InvalidOperationException("Pinned .NET runtime required.");
const int sessionCount = 8;
const int warm = 128;
const bool tracked = true;
var ownerField = typeof(ServerCallCancellationState).GetField("s_nextStreamOwnerId",
    BindingFlags.Static | BindingFlags.NonPublic)!;
long OwnerCount() => (long)ownerField.GetValue(null)!;
var initialOwnerCount = OwnerCount();
var service = new P01TrackingService(sessionCount);
var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
    .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
builder.ReplaceService<IP01TrackingService>(service);
var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
await using var server = (SharpLinkServer)builder.Build();
var registry = (ServerConnectionRegistry)typeof(SharpLinkServer).GetField("_connectionRegistry",
    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;
var clients = new List<SharpLinkClient>(sessionCount);
var calls = new IP01TrackingService[sessionCount];
var clientPeers = new ClientConnection[sessionCount];
var serverPeers = new ServerConnectionState[sessionCount];
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(100));
await server.StartAsync(stop.Token);
try
{
    for (var i = 0; i < sessionCount; i++)
    {
        var client = (SharpLinkClient)SharpClientBuilder.Create().UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseRequestTimeout(TimeSpan.FromSeconds(2)).Build();
        clients.Add(client);
        await client.ConnectAsync(stop.Token);
        var proxy = client.CreateProxy<IP01TrackingService>(new RpcProxyOptions());
        await proxy.PrepareAsync(TimeSpan.FromSeconds(3), stop.Token);
        calls[i] = proxy.Service;
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var peer) || selector.ObservedSession is not { } observed)
            throw new InvalidOperationException("Missing prepared peer.");
        clientPeers[i] = peer;
        serverPeers[i] = registry.SnapshotActive().Single(x => x.NStudyPhysicalIdentity == observed.PhysicalSessionId);
    }
    var physical = serverPeers.Select(p => p.NStudyPhysicalIdentity).ToArray();
    if (physical.Distinct().Count() != sessionCount) throw new InvalidOperationException("Sessions are not independent.");
    await Drain();
    var beforeAnyRequest = OwnerCount();
    int[] heldCounts = new int[sessionCount];
    if (tracked)
    {
        service.Hold = true;
        var pending = calls.Select((proxy,i) => proxy.TrackedAsync(i,17,stop.Token).AsTask()).ToArray();
        try
        {
            while (service.Entered != sessionCount)
                await Task.Delay(1,stop.Token);
            for (var i = 0; i < sessionCount; i++)
            {
                heldCounts[i] = serverPeers[i].CallCancellations.Count;
                if (heldCounts[i] != 1 || pending[i].IsCompleted)
                    throw new InvalidOperationException("Genuinely pending tracked state missing from a prepared session.");
            }
        }
        finally
        {
            service.Release();
            service.Hold = false;
        }
        var outputs = await Task.WhenAll(pending);
        for (var i = 0; i < sessionCount; i++)
            if (outputs[i] != i+17) throw new InvalidOperationException("Wrong held result.");
        await Drain();
    }
    await Batch(warm);
    await Drain();
    var beforeWarmWindow = OwnerCount();
    if (beforeAnyRequest != 0 || beforeWarmWindow < sessionCount)
        throw new InvalidOperationException("Tracked call did not create state for every held session.");
    if (args[2]!="no")
        throw new ArgumentException("This staged exact-TCP bridge supports only the ordinary no-pause check.");
    var report = await PipePacing.Consume(int.Parse(args[1]),false,args[3],args[4],
        (slot,id,token)=>calls[slot].TrackedAsync(slot,id,token),
        Drain,stop.Token);
    var json = JsonSerializer.SerializeToElement(report).EnumerateObject()
        .ToDictionary(p=>p.Name,p=>(object)p.Value, StringComparer.Ordinal);
    var runtimeServer = typeof(ServerCallCancellationState).Assembly;
    json["exactTcp"]=new { physical, heldCounts, source="standalone generated P01", beforeWarmWindow,
                    finalOwners=OwnerCount(), serverMvid=runtimeServer.ManifestModule.ModuleVersionId,
                    server=runtimeServer.Location };
    using var file=File.Open(args[5],FileMode.CreateNew,FileAccess.Write);
    JsonSerializer.Serialize(file,json);
}
finally
{
    foreach (var client in clients)
        await client.DisposeAsync();
}
return;

Task Batch(int count)
{
    var runs = new Task[sessionCount];
    for (var i = 0; i < sessionCount; i++) runs[i] = Run(i,count);
    return Task.WhenAll(runs);
}
async Task Run(int index, int count)
{
    var proxy = calls[index];
    for (var n = 0; n < count; n++)
    {
        var answer = await proxy.TrackedAsync(index,n,stop.Token);
        if (answer != index+n) throw new InvalidOperationException("Unexpected response.");
    }
}
async Task Drain()
{
    while (true)
    {
        if (registry.Count != sessionCount)
            throw new InvalidOperationException("Physical connection count changed.");
        var empty = server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0;
        for (var i = 0; i < sessionCount; i++)
        {
            var c = clientPeers[i];
            var s = serverPeers[i];
            if (clients[i].ReadyConnectionCount != 1 || !c.CanAcceptCalls || !s.Session.CanAcceptCalls ||
                !registry.TryGetValue(s.Session.Id,out var current) || !ReferenceEquals(s,current))
                throw new InvalidOperationException("Physical session changed.");
            empty &= ((ISharpLinkClientDrainInspector)clients[i]).ActiveCallCount == 0 &&
                c.ActiveCallCount == 0 && c.CallAdmissionReservationCount == 0 &&
                c.Session.QueuedSendBytes == 0 && c.Session.HasPendingSendPumpIdleWait &&
                s.ActiveCalls == 0 && s.CallCancellations.Count == 0 &&
                s.Session.QueuedSendBytes == 0 && s.Session.HasPendingSendPumpIdleWait;
        }
        if (empty) return;
        await Task.Delay(1,stop.Token);
    }
}

[RpcContract]
public interface IP01TrackingService : IService
{
    ValueTask<int> TrackedAsync(int slot,int value,CancellationToken cancellationToken=default);
    [NonCancellable]
    ValueTask<int> BypassAsync(int slot,int value);
}

[RpcService]
public sealed class P01TrackingService : IP01TrackingService
{
    private readonly TaskCompletionSource<int>[] _holds;
    private bool _hold;
    private int _entered,_tracked,_bypass;
    public P01TrackingService() : this(1) { }
    internal P01TrackingService(int count)
        => _holds=Enumerable.Range(0,count).Select(_ =>new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
    internal bool Hold { set => Volatile.Write(ref _hold,value); }
    internal int Entered => Volatile.Read(ref _entered);
    internal int TrackedCalls=>Volatile.Read(ref _tracked);
    internal int BypassCalls=>Volatile.Read(ref _bypass);
    internal void Release() { for(int i=0;i<_holds.Length;i++) _holds[i].TrySetResult(i+17); }
    public ValueTask<int> TrackedAsync(int slot,int value,CancellationToken cancellationToken=default)
    {
        if (!cancellationToken.CanBeCanceled) throw new InvalidOperationException("Missing cooperative token.");
        Interlocked.Increment(ref _tracked);
        if (!Volatile.Read(ref _hold)) return YieldingSum(slot,value);
        var held=_holds[slot].Task;
        Interlocked.Increment(ref _entered);
        return new(held);
    }
    private static async ValueTask<int> YieldingSum(int slot,int value)
    {
        await Task.Yield();
        return slot+value;
    }
    public ValueTask<int> BypassAsync(int slot,int value)
    {
        Interlocked.Increment(ref _bypass);
        return new(slot+value);
    }
}
