using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

internal static class RpcFeaturePeer
{
    internal static readonly TimeSpan PeerWatchdog = TimeSpan.FromSeconds(15);
    // Leave room to reap the peer and observe teardown before Python's outer 90s timeout.
    private static readonly TimeSpan s_cellLimit = TimeSpan.FromSeconds(55);
    internal enum Command : byte { Prepare = 1, Hold, Release, Begin, End, Stop, Finish }

    // One reusable deadline per peer. Killing the child releases a blocked pipe read
    // even if the client is currently in a synchronous IPC exchange. The outer wait
    // also bounds a pending RPC, independently of its configured request timeout.
    internal static async Task RunWithPeerAsync(Process process, TimeSpan timeout, Func<CancellationTokenSource, Task> run)
    {
        using var deadline = new CancellationTokenSource();
        using var terminate = deadline.Token.UnsafeRegister(static state => KillPeer((Process)state!), process);
        using var total = new CancellationTokenSource(s_cellLimit);
        using var expire = total.Token.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), deadline);
        Task? work = null;
        deadline.CancelAfter(timeout);
        try
        {
            work = run(deadline);
            await work.WaitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (Exception failure) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Feature peer missed its IPC or RPC deadline.", failure);
        }
        finally
        {
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            try { KillPeer(process); }
            finally { await process.WaitForExitAsync().WaitAsync(PeerWatchdog).ConfigureAwait(false); }
            if (work is { IsCompletedSuccessfully: false })
            {
                // Observe teardown after closing the socket. A broken benchmark task
                // cannot prevent reaping the actual peer.
                try { await work.WaitAsync(PeerWatchdog).ConfigureAwait(false); }
                catch (Exception) { /* The original scenario failure remains authoritative. */ }
            }
        }
    }

    private static void KillPeer(Process process)
    {
        if (process.HasExited)
            return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
    }

    internal static void WaitUntil(Func<bool> ready)
    {
        var start = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (!ready())
        {
            if (Stopwatch.GetElapsedTime(start) >= PeerWatchdog)
                throw new TimeoutException("The feature witness or original Session drain did not arrive.");
            spin.SpinOnce();
        }
    }

    internal static ProcessStartInfo CreatePeerStart(string entry, string mode)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Host path missing."))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(RpcFeaturePeer).Assembly.Location);
        start.ArgumentList.Add(entry);
        if (mode == "timeout-test-peer")
        {
            start.ArgumentList.Add(mode);
        }
        else
        {
            start.ArgumentList.Add("peer");
            start.ArgumentList.Add(mode);
        }
        return start;
    }

    internal static void Send(Stream stream, Command command) { stream.WriteByte((byte)command); stream.Flush(); }
    internal static void Ack(Stream stream) { stream.WriteByte(1); stream.Flush(); }
    internal static void ExpectAck(Stream stream)
    {
        if (stream.ReadByte() != 1)
            throw new IOException("Feature peer failed before acknowledging the command.");
    }

    internal static void SendInt(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        stream.Write(bytes);
        stream.Flush();
    }

    internal static long ReceiveInt(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[8];
        stream.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt64LittleEndian(bytes);
    }

    internal static void SendGuid(Stream stream, Guid value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes);
        stream.Write(bytes);
        stream.Flush();
    }

    internal static Guid ReceiveGuid(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[16];
        stream.ReadExactly(bytes);
        return new(bytes);
    }
}
