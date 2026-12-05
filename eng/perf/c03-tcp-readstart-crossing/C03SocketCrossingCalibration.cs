// Exercise the actual .NET NetworkStream / socket ValueTask source.
// No production private API and no artificial managed queue substitute.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

internal static class C03SocketCrossingCalibration
{
    private const int Repeats = 128;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private sealed record Row(string Mode, int Index, long RegistrationBytes, bool CompletedBeforeRegistration,
        bool InitialPending, bool CallbackExactlyOnce, int Result, byte Payload);

    internal static void Run(string output)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var rows = new List<Row>(Repeats * 2);
        string? error = null;
        try
        {
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            sender.Connect(listener.LocalEndPoint!);
            using var receiver = listener.Accept();
            sender.NoDelay = receiver.NoDelay = true;
            using var stream = new NetworkStream(receiver, ownsSocket: false);
            using var cancellation = new CancellationTokenSource();
            using var signal = new AutoResetEvent(false);
            int callbacks = 0;
            Action continuation = () =>
            {
                Interlocked.Increment(ref callbacks);
                signal.Set();
            };
            var payload = new byte[] { 0x5a };
            var buffer = new byte[1];

            for (var i = -16; i < Repeats; i++)
            {
                foreach (var late in new[] { false, true })
                {
                    var beforeCallbacks = Volatile.Read(ref callbacks);
                    var read = stream.ReadAsync(buffer.AsMemory(), cancellation.Token);
                    var awaiter = read.ConfigureAwait(false).GetAwaiter();
                    var initialPending = !awaiter.IsCompleted;
                    if (!initialPending)
                        throw new InvalidOperationException("Expected a genuinely pending receive before sending.");
                    if (late)
                    {
                        Send(sender, payload);
                        var deadline = Stopwatch.GetTimestamp();
                        while (!awaiter.IsCompleted)
                        {
                            if (Stopwatch.GetElapsedTime(deadline) >= Timeout)
                                throw new TimeoutException("Socket receive did not complete before forced registration.");
                            Thread.Yield();
                        }
                    }

                    var complete = awaiter.IsCompleted;
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    awaiter.UnsafeOnCompleted(continuation);
                    var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

                    if (!late)
                        Send(sender, payload);
                    if (!signal.WaitOne(Timeout))
                        throw new TimeoutException("Socket await callback did not execute.");
                    var count = awaiter.GetResult();
                    var once = Volatile.Read(ref callbacks) == beforeCallbacks + 1;
                    if (i >= 0)
                        rows.Add(new(late ? "late" : "early", i, bytes, complete,
                            initialPending, once, count, buffer[0]));
                }
            }
        }
        catch (Exception e)
        {
            error = e.ToString();
        }

        bool valid = error is null && rows.Count == Repeats * 2;
        var earlyCount = 0;
        var lateCount = 0;
        foreach (var row in rows)
        {
            if (row.Mode == "early")
                earlyCount++;
            else
                lateCount++;
            valid &= row.InitialPending && row.CallbackExactlyOnce && row.Result == 1 &&
                row.Payload == 0x5a && row.CompletedBeforeRegistration == (row.Mode == "late") &&
                row.RegistrationBytes == (row.Mode == "late" ? 32 : 0);
        }
        valid &= earlyCount == Repeats && lateCount == Repeats;
        var report = new
        {
            Status = valid ? "CALIBRATED_SOCKET_CROSSING" : "INCONCLUSIVE",
            Error = error,
            Framework = RuntimeInformation.FrameworkDescription,
            RuntimePatch = Environment.Version.ToString(),
            SocketsVersion = typeof(Socket).Assembly.FullName,
            RepetitionsPerMode = Repeats,
            Rows = rows,
        };
        File.WriteAllText(output, JsonSerializer.Serialize(report,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }) + "\n");
        Console.WriteLine("Socket calibration: " + report.Status);
        if (error is not null)
            Console.Error.WriteLine(error);
        if (!valid)
            Environment.ExitCode = 2;
    }

    private static void Send(Socket sender, byte[] bytes)
    {
        if (sender.Send(bytes, SocketFlags.None) != bytes.Length)
            throw new IOException("Expected one-byte send.");
    }
}
