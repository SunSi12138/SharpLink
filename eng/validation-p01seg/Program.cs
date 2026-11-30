using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

if (args.Length != 3 || args[0] is not ("probe" or "smoke" or "measure") ||
    !int.TryParse(args[1], out int items) || items is not (16 or 257) ||
    !int.TryParse(args[2], out int concurrency) || concurrency is not (1 or 8))
    throw new ArgumentException("probe|smoke|measure 16|257 1|8");

bool instrumented = args[0] == "probe", measured = args[0] == "measure";
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(150));
var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
    .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20)).ReplaceService<IStreamProbe>(new StreamProbe());
var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
await using var server = (SharpLinkServer)builder.Build();
await server.StartAsync(deadline.Token);
await using var client = (SharpLinkClient)SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
    .UseConnectionPool(o => { o.MinConnections = 1; o.MaxConnections = 1; })
    .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20)).UseRequestTimeout(TimeSpan.FromSeconds(10)).Build();
await client.ConnectAsync(deadline.Token);
var handle = client.CreateProxy<IStreamProbe>();
await handle.PrepareAsync(TimeSpan.FromSeconds(10), deadline.Token);
var rpc = handle.Service;
var selector = client.GetVersionConnections().Single();
if (!selector.TryGetConnection(out var peer) || peer is null) throw new InvalidOperationException("Lost client peer.");
var registry = (ServerConnectionRegistry)typeof(SharpLinkServer).GetField("_connectionRegistry", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(server)!;
var srv = registry.SnapshotActive().Single();
if (selector.ObservedSession is not { } ns || ns.PhysicalSessionId != srv.NStudyPhysicalIdentity) throw new Exception("Session mismatch.");
var type = typeof(SharpLink.Runtime.PooledAsyncStreamDispatcher<int>);
var counts = new[]{"Enqueued","WireBytes","Credited","CreditBytes","Expanded","Recycled","Rented","Returned","Pending"};
var fields = counts.Select(s => type.GetField("Probe"+s, BindingFlags.Static|BindingFlags.NonPublic)).ToArray();
if (fields.Any(f => (f is not null) != instrumented)) throw new Exception("Wrong binary for probe mode.");
long[] Snapshot() => fields.Select(f => (long)f!.GetValue(null)!).ToArray();
bool Drained() {
    var binding = srv.NStudyBindings.Snapshot();
    if (client.ReadyConnectionCount!=1 || !peer.CanAcceptCalls || !registry.TryGetValue(srv.Session.Id,out var live) ||
        !ReferenceEquals(live,srv) || !srv.Session.CanAcceptCalls || binding.Open < 1 || binding.Retiring != 0)
        throw new Exception("Lost, reconnected or retired original session/binding.");
    return ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 && peer.ActiveCallCount == 0 &&
        peer.CallAdmissionReservationCount == 0 && peer.Session.QueuedSendBytes == 0 && peer.Session.HasPendingSendPumpIdleWait &&
        peer.Session.StreamManager.ActiveStreamCount == 0 && srv.Session.StreamManager.ActiveStreamCount == 0 &&
        server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
        srv.ActiveCalls == 0 && srv.CallCancellations.Count == 0 && srv.Session.QueuedSendBytes == 0 &&
        srv.Session.HasPendingSendPumpIdleWait && binding.Users == 0;
}
void Drain() { if (!SpinWait.SpinUntil(Drained, TimeSpan.FromSeconds(8))) throw new Exception("Physical drain timed out."); }

using var process = Process.GetCurrentProcess();
int cap = (measured ? 1_048_576 : 16384)/concurrency;
long[][] stamps = Enumerable.Range(0,concurrency).Select(_=>new long[cap]).ToArray();
foreach(var buf in stamps) Array.Fill(buf,-1);
// No per-item timer, allocation, or test hook is introduced in the pristine timed product.
// One consumer owns one row and records payload-value identity; no contended metric atomics.
async Task<(int Count,long Pending,long MidPending)> Worker(int w, Task<(long Start,long End)> gate, int fixedCount) {
    var (start,end)=await gate.ConfigureAwait(false);
    int count=0; long pending=0,mid=0, tick=Stopwatch.GetTimestamp();
    while(fixedCount>0 ? count<fixedCount : tick<end) {
        int seed=unchecked(w*230_000_000 + count*379); int seen=0;
        await using (var it = rpc.DownloadAsync(items,seed).GetAsyncEnumerator(deadline.Token)) {
            while(true) {
                var next=it.MoveNextAsync();
                if (!next.IsCompleted) { pending++; if(seen>0 && seen<items) mid++; }
                if (!await next.ConfigureAwait(false)) break;
                if (seen>=items || it.Current!=unchecked(seed+seen)) throw new Exception("Unexpected stream contents/order.");
                seen++;
            }
        }
        if(seen!=items || count>=cap) throw new Exception("Missing items or insufficient sample storage.");
        stamps[w][count++]=Stopwatch.GetTimestamp()-tick; tick=Stopwatch.GetTimestamp();
    }
    return(count,pending,mid);
}
async Task<Result> Window(int seconds,int fixedCount) {
    Drain();
    var tcs=new TaskCompletionSource<(long,long)>(TaskCreationOptions.RunContinuationsAsynchronously);
    var all=Task.WhenAll(Enumerable.Range(0,concurrency).Select(i=>Worker(i,tcs.Task,fixedCount)).ToArray());
    process.Refresh(); double cpu=process.TotalProcessorTime.TotalSeconds;
    long alloc=GC.GetTotalAllocatedBytes(precise:true), start=Stopwatch.GetTimestamp();
    tcs.SetResult((start,start+seconds*Stopwatch.Frequency));
    var rows=await all.ConfigureAwait(false);
    long consumerEnd=Stopwatch.GetTimestamp(); Drain(); long end=Stopwatch.GetTimestamp();
    alloc=GC.GetTotalAllocatedBytes(precise:true)-alloc; process.Refresh();
    return new(rows.Select(r=>r.Count).ToArray(),rows.Sum(r=>r.Pending),rows.Sum(r=>r.MidPending),
        (end-start)/(double)Stopwatch.Frequency,(end-consumerEnd)/(double)Stopwatch.Frequency,
        alloc,process.TotalProcessorTime.TotalSeconds-cpu);
}
await Window(measured?15:0,measured?0:16); // Both fixed count smoke arms exercise warm/steady cases.
var before=instrumented?Snapshot():null;
var result=await Window(measured?30:0,measured?0:128);
var n=result.PerWorker.Sum();
if (result.PerWorker.Any(c=>c==0) || result.Pending==0 || (items==257 && result.MidPending==0))
    throw new Exception($"Inadequate measured work/pending: {n}/{result.Pending}/{result.MidPending}.");
Dictionary<string,long>? delta=null;
if(instrumented) {
    var after=Snapshot();
    delta=Enumerable.Range(0,counts.Length).ToDictionary(i=>counts[i],i=>after[i]-before![i]);
    if(delta["Enqueued"]!=(long)n*items || delta["Credited"]!=delta["Enqueued"] ||
       delta["WireBytes"]<=0 || delta["CreditBytes"]!=delta["WireBytes"] ||
       delta["Expanded"]!=delta["Recycled"] || (items==16?delta["Expanded"]!=0:delta["Expanded"]<n) ||
       delta["Rented"]!=n || delta["Returned"]!=n || delta["Pending"]==0) throw new Exception("Counter controls failed: "+JsonSerializer.Serialize(delta));
}
var sorted=new long[n]; int idx=0;
for(int i=0;i<concurrency;i++){Array.Copy(stamps[i],0,sorted,idx,result.PerWorker[i]);idx+=result.PerWorker[i];}
Array.Sort(sorted);
double Us(double p)=>sorted[(int)Math.Ceiling(n*p)-1]*1e6/Stopwatch.Frequency;
Console.WriteLine("RESULT "+JsonSerializer.Serialize(new {
    mode=args[0],items,concurrency,physicalSession=srv.NStudyPhysicalIdentity,operations=n,validatedItems=(long)n*items,
    pending=result.Pending,midPending=result.MidPending,physicalDrainSeconds=result.DrainSecs,duration=result.Seconds,
    throughput=n/result.Seconds,cpuUs=result.CpuSeconds*1e6/n,p50=Us(.5),p95=Us(.95),p99=Us(.99),p999=Us(.999),
    bytes=result.Bytes,bStream=(double)result.Bytes/n,bItem=(double)result.Bytes/(n*items),
    runtime=System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,serverGc=System.Runtime.GCSettings.IsServerGC,
    processorCount=Environment.ProcessorCount,frequency=Stopwatch.Frequency,delta
}));
internal sealed record Result(int[] PerWorker,long Pending,long MidPending,double Seconds,double DrainSecs,long Bytes,double CpuSeconds);
[RpcContract] public interface IStreamProbe : IService { [NonCancellable] IAsyncEnumerable<int> DownloadAsync(int count,int seed); }
public sealed class StreamProbe : IStreamProbe {
    public async IAsyncEnumerable<int> DownloadAsync(int count,int seed) {
        for(int i=0;i<count;i++) {
            // Same one asynchronous producer yield per stream on both arms.
            if(i==count/2) await Task.Yield();
            yield return unchecked(seed+i);
        }
    }
}
