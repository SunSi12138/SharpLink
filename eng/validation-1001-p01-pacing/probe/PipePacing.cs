using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading.Channels;

internal static class PipePacing
{
    const int Slots=8, Capacity=8, FrameBytes=24;
    const int SetFlags=4, GetFlags=3, Nonblock=0x800, Again=11;
    internal delegate ValueTask<int> RpcInvoke(int slot,int id,CancellationToken stop);
    private record struct Issuance(long Due,long Wake,long Handoff,int Cpu,string? Status);
    private struct Receipt
    {
        public long Due, Wake, Received, Handed, Started, Terminal;
        public int Cpu;
        public string? Status;
    }
    internal static object Issue(int count,int rate,string path)
    {
        if (count<=0 || rate<=0 || File.Exists(path) || Native.Cpu()!=0)
            throw new ArgumentException("Wrong fixed issuer setup.");
        var rows=new Issuance[count];
        var flags=Native.Fcntl(1,GetFlags,0);
        if(flags<0 || Native.Fcntl(1,SetFlags,flags|Nonblock)!=0)
            throw new InvalidOperationException("Cannot set nonblocking pipe.");
        Span<byte> packet=stackalloc byte[FrameBytes];
        long f=Stopwatch.Frequency;
        long epoch=Stopwatch.GetTimestamp()+f/20;
        Encode(packet,-1,epoch,f);
        if (!TrySend(packet)) throw new InvalidOperationException("Pipe must accept header.");
        string? schedBefore=Read("/proc/thread-self/schedstat");
        string? statusBefore=Read("/proc/thread-self/status");
        WaitUntil(epoch);
        var issuerCpuBefore=Native.CpuNs();
        for(int id=0;id<count;id++)
        {
            var due=epoch+(long)id*f/rate;
            WaitUntil(due);
            var wake=Stopwatch.GetTimestamp();
            Encode(packet,id,due,wake);
            var successful=TrySend(packet);
            rows[id]=new(due,wake,Stopwatch.GetTimestamp(),Native.Cpu(),
                successful?"Issued":"PipeFull");
        }
        var finished=Stopwatch.GetTimestamp();
        var issuerCpuAfter=Native.CpuNs();
        string? schedAfter=Read("/proc/thread-self/schedstat");
        string? statusAfter=Read("/proc/thread-self/status");
        // Close only the issuing endpoint so receiver can finish while we serialize outside the sample.
        if(Native.Close(1)!=0) throw new InvalidOperationException("Issuer EOF failed.");
        using (var w=GzipOutput(path))
        {
            w.WriteLine("id\tdue\twake\thandoff\tcpu\tstatus");
            for(int id=0;id<count;id++)
            {
                var x=rows[id];
                w.WriteLine($"{id}\t{x.Due}\t{x.Wake}\t{x.Handoff}\t{x.Cpu}\t{x.Status}");
            }
        }
        return new { count,rate,epoch,frequency=f, finished,issuerCpuNs=issuerCpuAfter-issuerCpuBefore,
            runtime=RuntimeInformation.FrameworkDescription, schedBefore,schedAfter,statusBefore,statusAfter };
    }

    internal static async Task<object> Consume(int count,bool pause,string ready,string path,
        RpcInvoke invoke, Func<Task> drain, CancellationToken stop)
    {
        if (count<=0 || File.Exists(ready) || File.Exists(path) || Native.Cpu() is <1 or >3)
            throw new ArgumentException("Wrong receiver setup.");
        var rows=new Receipt[count];
        var pipes=new Channel<int>[Slots];
        var active=new Task[Slots];
        var pausePoints=new (int Id,long Start,long Finish)[2];
        long f=Stopwatch.Frequency;
        for(int slot=0;slot<Slots;slot++)
        {
            var channel=Channel.CreateBounded<int>(new BoundedChannelOptions(Capacity)
            {
                FullMode=BoundedChannelFullMode.Wait,SingleReader=true,SingleWriter=true,
                AllowSynchronousContinuations=false
            });
            // Force every bounded queue to allocate its full backing store before the schedule.
            for(int j=0;j<Capacity;j++) if(!channel.Writer.TryWrite(-1))throw new InvalidOperationException("Preallocation fill.");
            for(int j=0;j<Capacity;j++) if(!channel.Reader.TryRead(out var x) || x!=-1)throw new InvalidOperationException("Preallocation drain.");
            pipes[slot]=channel;
            active[slot]=Work(slot);
        }
        long epoch=0;
#if P01_TCP_AA_COUNTERS
        using var windowProcess=Process.GetCurrentProcess();
        long counterStart=0,cpuBefore=0,bytesBefore=0;
#endif
        int seen=0;
        string? readerBefore=null,readerAfter=null,statusBefore=null,statusAfter=null;
        Exception? ingressIssue=null;
        var reader=new Thread(ReadPipe) { IsBackground=true,Name="P01 pinned-pipe reader" };
        reader.Start();
        using(File.Open(ready,FileMode.CreateNew,FileAccess.Write)) {}
        await Task.WhenAll(active);
        if(!reader.Join(3000) || ingressIssue is not null) throw new InvalidOperationException("Failed pipe ingress.",ingressIssue);
        await drain();
        var drained=Stopwatch.GetTimestamp();
#if P01_TCP_AA_COUNTERS
        var bytesAfter=GC.GetTotalAllocatedBytes(precise:true);
        windowProcess.Refresh();
        var cpuAfter=windowProcess.TotalProcessorTime.Ticks;
        var counterEnd=Stopwatch.GetTimestamp();
#endif
        using(var w=GzipOutput(path))
        {
            w.WriteLine("id\tdue\twake\treceived\thanded\tstarted\tterminal\tconsumerCpu\tstatus");
            for(int id=0;id<count;id++)
            {
                var x=rows[id];
                w.WriteLine($"{id}\t{x.Due}\t{x.Wake}\t{x.Received}\t{x.Handed}\t{x.Started}\t{x.Terminal}\t{x.Cpu}\t{x.Status??"NotReceived"}");
            }
        }
        return new { count,seen,epoch,frequency=f,drained,queueCapacity=Capacity,pause,
            runtime=RuntimeInformation.FrameworkDescription, readerBefore,readerAfter,statusBefore,statusAfter,
#if P01_TCP_AA_COUNTERS
            tcpWindow=new { scope="receiver-process/header-to-physical-drain",counterStart,counterEnd,
                cpuBefore,cpuAfter,bytesBefore,bytesAfter },
#endif
            pauses=pausePoints.Where(p=>p.Finish!=0).Select(p=>new{p.Id,p.Start,p.Finish}) };

        void ReadPipe()
        {
            try
            {
                readerBefore=Read("/proc/thread-self/schedstat");
                statusBefore=Read("/proc/thread-self/status");
                using var pipe=Console.OpenStandardInput();
                Span<byte> frame=stackalloc byte[FrameBytes];
                pipe.ReadExactly(frame);
                if (BinaryPrimitives.ReadInt64LittleEndian(frame)!=-1 ||
                    BinaryPrimitives.ReadInt64LittleEndian(frame[16..])!=f) throw new InvalidOperationException("Bad pipe clock header.");
                epoch=BinaryPrimitives.ReadInt64LittleEndian(frame[8..]);
#if P01_TCP_AA_COUNTERS
                windowProcess.Refresh();
                cpuBefore=windowProcess.TotalProcessorTime.Ticks;
                bytesBefore=GC.GetTotalAllocatedBytes(precise:true);
                counterStart=Stopwatch.GetTimestamp();
#endif
                var last=-1;
                while(true)
                {
                    var first=pipe.Read(frame);
                    if(first==0)break;
                    if(first<frame.Length)pipe.ReadExactly(frame[first..]);
                    var received=Stopwatch.GetTimestamp();
                    var id=checked((int)BinaryPrimitives.ReadInt64LittleEndian(frame));
                    if(id<=last || id>=count)throw new InvalidOperationException("Nonmonotonic id.");
                    last=id;
                    rows[id].Due=BinaryPrimitives.ReadInt64LittleEndian(frame[8..]);
                    rows[id].Wake=BinaryPrimitives.ReadInt64LittleEndian(frame[16..]);
                    rows[id].Received=received;
                    if(!pipes[id%Slots].Writer.TryWrite(id))
                    {
                        rows[id].Status="SinkFull";
                        rows[id].Terminal=Stopwatch.GetTimestamp();
                    }
                    rows[id].Handed=Stopwatch.GetTimestamp();
                    seen++;
                }
                readerAfter=Read("/proc/thread-self/schedstat");
                statusAfter=Read("/proc/thread-self/status");
            }
            catch(Exception ex){ingressIssue=ex;}
            finally { foreach(var q in pipes)q.Writer.TryComplete(); }
        }

        async Task Work(int slot)
        {
            var rr=pipes[slot].Reader;
            while(await rr.WaitToReadAsync().ConfigureAwait(false))
            while(rr.TryRead(out var id))
            {
                if(pause && slot==0 && (id==8*Slots || id==50*Slots))
                {
                    var j=id==8*Slots?0:1;
                    var t=Stopwatch.GetTimestamp();
                    await Task.Delay(j==0?12:150).ConfigureAwait(false);
                    pausePoints[j]=(id,t,Stopwatch.GetTimestamp());
                }
                var now=Stopwatch.GetTimestamp();
                rows[id].Cpu=Native.Cpu();
                if(now-rows[id].Due>40*f/1000)
                {
                    rows[id].Status="Missed";
                    rows[id].Terminal=now;
                    continue;
                }
                rows[id].Started=now;
                try
                {
                    rows[id].Status=await invoke(slot,id,stop).ConfigureAwait(false)==slot+id?"Success":"Fault";
                }
                catch(TimeoutException) { rows[id].Status="Timeout"; }
                catch(OperationCanceledException) { rows[id].Status="Cancelled"; }
                catch(Exception ex) { rows[id].Status= ex.GetType().Name=="SharpLinkException" &&
                    string.Equals(ex.GetType().GetProperty("Code")?.GetValue(ex)?.ToString(),"DeadlineExceeded",StringComparison.Ordinal)
                    ?"Timeout":"Fault"; }
                rows[id].Terminal=Stopwatch.GetTimestamp();
            }
        }
    }

    // Same absolute pressure clock as the original P01 offer generator.
    static void WaitUntil(long target)
    {
        while(Stopwatch.GetTimestamp()<target)Thread.SpinWait(16);
    }
    static string? Read(string path)
    {
        try { return File.ReadAllText(path); } catch(IOException) { return null; }
        catch(UnauthorizedAccessException) { return null; }
    }
    static StreamWriter GzipOutput(string path) => new(new GZipStream(
        File.Open(path,FileMode.CreateNew,FileAccess.Write),CompressionLevel.Fastest));
    static void Encode(Span<byte> frame,long id,long due,long wake)
    {
        BinaryPrimitives.WriteInt64LittleEndian(frame,id);
        BinaryPrimitives.WriteInt64LittleEndian(frame[8..],due);
        BinaryPrimitives.WriteInt64LittleEndian(frame[16..],wake);
    }
    static unsafe bool TrySend(Span<byte> frame)
    {
        fixed(byte* ptr=frame)
        {
            long n=Native.Write(1,ptr,(nuint)frame.Length);
            if(n==frame.Length)return true;
            if(n<0 && Marshal.GetLastPInvokeError()==Again)return false;
            throw new IOException($"Pipe wrote {n} bytes (errno {Marshal.GetLastPInvokeError()}).");
        }
    }
    static class Native
    {
        [DllImport("libc",EntryPoint="sched_getcpu")] internal static extern int Cpu();
        [DllImport("libc",EntryPoint="fcntl",SetLastError=true)] internal static extern int Fcntl(int fd,int command,int parameter);
        [DllImport("libc",EntryPoint="close",SetLastError=true)] internal static extern int Close(int fd);
        [DllImport("libc",EntryPoint="write",SetLastError=true)]
        internal static extern unsafe long Write(int fd,byte* bytes,nuint count);
        [StructLayout(LayoutKind.Sequential)] struct Timespec{public long Sec,Ns;}
        [DllImport("libc",EntryPoint="clock_gettime")] static extern int ClockGetTime(int kind,out Timespec ts);
        internal static long CpuNs()
        {
            if(ClockGetTime(3,out var ts)!=0)throw new InvalidOperationException("Thread CPU clock unavailable.");
            return checked(ts.Sec*1_000_000_000+ts.Ns);
        }
    }
}
