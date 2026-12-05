using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace C03SaeaReceiveFeasibility;

// Standalone diagnostic only. All operations use public .NET APIs.
internal static class Program
{
    private const int Repeats = 4096;
    private const int Warmup = 256;
    private const int CrossingRepeats = 128;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NegativeObservation = TimeSpan.FromMilliseconds(100);

    private sealed record ControlRow(string Mode, int Index, long RegistrationBytes,
        bool CompletedBeforeRegistration, bool CallbackExactlyOnce, bool CorrectPayload);
    private sealed record DirectRow(string Mode, int Index, long SetBufferBytes, long ReceiveStartBytes,
        bool Pending, int CallbackCount, bool CorrectPayload);
    private sealed record CancellationRow(string Action, bool InitiallyPending, bool CompletedWithoutPeerData,
        bool ReceivedOriginalPayload, bool RecoveredSameSocket, bool Destructive, string? Error);

    public static int Main(string[] args)
    {
        if (args.Length != 1)
            throw new ArgumentException("Pass one JSON receipt path.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[0]))!);
        var control = new List<ControlRow>(CrossingRepeats * 2);
        var direct = new List<DirectRow>(Repeats * 2);
        var cancellation = new List<CancellationRow>();
        var overloads = typeof(Socket).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Where(m => m.Name == nameof(Socket.ReceiveAsync))
            .Select(m => m.ToString()!)
            .OrderBy(s => s, StringComparer.Ordinal).ToArray();
        var cancellableEventArgs = typeof(Socket).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Any(m => m.Name == nameof(Socket.ReceiveAsync)
                && m.GetParameters().Any(p => p.ParameterType == typeof(SocketAsyncEventArgs))
                && m.GetParameters().Any(p => p.ParameterType == typeof(CancellationToken)));

        string? error = null;
        try
        {
            CalibrateCrossing(control);
            MeasureRetainedEventArgs(direct);
            cancellation.Add(CancellableControl());
            cancellation.Add(NonDestructiveAttempt(disposeArgs: false));
            cancellation.Add(NonDestructiveAttempt(disposeArgs: true));
            cancellation.Add(CloseSocketControl());
        }
        catch (Exception ex)
        {
            error = ex.ToString();
        }

        var controlSummary = control.GroupBy(r => r.Mode).Select(g => new
        {
            Mode = g.Key,
            Count = g.Count(),
            Histogram = g.GroupBy(r => r.RegistrationBytes).ToDictionary(h => h.Key, h => h.Count()),
            Correct = g.All(r => r.CallbackExactlyOnce && r.CorrectPayload)
        }).ToArray();
        var directSummary = direct.GroupBy(r => r.Mode).Select(g => new
        {
            Mode = g.Key,
            Count = g.Count(),
            Pending = g.Count(r => r.Pending),
            SetBufferHistogram = g.GroupBy(r => r.SetBufferBytes).ToDictionary(h => h.Key, h => h.Count()),
            ReceiveStartHistogram = g.GroupBy(r => r.ReceiveStartBytes).ToDictionary(h => h.Key, h => h.Count()),
            Correct = g.All(r => r.CorrectPayload && r.CallbackCount == (r.Pending ? 1 : 0)),
            AllocatingStartScopes = g.Count(r => r.ReceiveStartBytes > 0),
            StartBytes = g.Sum(r => r.ReceiveStartBytes)
        }).ToArray();

        bool validControl = control.Count == 2 * CrossingRepeats &&
            control.Count(r => r.Mode == "early") == CrossingRepeats &&
            control.Count(r => r.Mode == "late") == CrossingRepeats &&
            control.All(r => r.CallbackExactlyOnce && r.CorrectPayload &&
                r.CompletedBeforeRegistration == (r.Mode == "late") &&
                r.RegistrationBytes == (r.Mode == "late" ? 32 : 0));
        bool validDirect = direct.Count == 2 * Repeats &&
            direct.Count(r => r.Mode == "pending") == Repeats &&
            direct.Count(r => r.Mode == "prebuffered") == Repeats &&
            direct.All(r => r.CorrectPayload && r.CallbackCount == (r.Pending ? 1 : 0) &&
                (r.Mode != "pending" || r.Pending));
        bool validCancellation = cancellation.Count == 4 &&
            cancellation[0] is { Action: "token-control", InitiallyPending: true,
                CompletedWithoutPeerData: true, RecoveredSameSocket: true, Destructive: false, Error: null } &&
            cancellation[1] is { Action: "CancelConnectAsync", InitiallyPending: true,
                CompletedWithoutPeerData: false, ReceivedOriginalPayload: true,
                RecoveredSameSocket: true, Destructive: false, Error: null } &&
            cancellation[2] is { Action: "DisposeEventArgs", InitiallyPending: true,
                CompletedWithoutPeerData: false, ReceivedOriginalPayload: true,
                RecoveredSameSocket: true, Destructive: false, Error: null } &&
            cancellation[3] is { Action: "CloseSocket", InitiallyPending: true,
                CompletedWithoutPeerData: true, RecoveredSameSocket: false, Destructive: true, Error: null };

        // A successful diagnostic is not a product qualification. It shows
        // why the public event-args receive cannot replace a cancellable read.
        var status = error is null && validControl && validDirect && validCancellation && !cancellableEventArgs
            ? "PUBLIC_SAEA_CANCEL_CONTRACT_BLOCKED"
            : "INCONCLUSIVE_OR_PUBLIC_API_CHANGED";
        var summary = new
        {
            Status = status, Error = error, Framework = RuntimeInformation.FrameworkDescription,
            RuntimePatch = Environment.Version.ToString(), OS = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            SocketsAssembly = typeof(Socket).Assembly.FullName,
            SocketsInformationalVersion = typeof(Socket).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            PublicReceiveOverloads = overloads, PublicCancellableEventArgsReceive = cancellableEventArgs,
            ControlValid = validControl, DirectValid = validDirect, CancellationValid = validCancellation,
            Control = controlSummary, Direct = directSummary, Cancellation = cancellation
        };
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        File.WriteAllText(args[0], JsonSerializer.Serialize(new
        {
            Summary = summary, ControlRows = control, DirectRows = direct
        }, options) + Environment.NewLine);
        Console.WriteLine("Feasibility " + JsonSerializer.Serialize(summary));
        return status == "PUBLIC_SAEA_CANCEL_CONTRACT_BLOCKED" ? 0 : 2;
    }

    private static void CalibrateCrossing(List<ControlRow> rows)
    {
        using var pair = new SocketPair();
        using var stream = new NetworkStream(pair.Receiver, ownsSocket: false);
        using var token = new CancellationTokenSource();
        using var signal = new AutoResetEvent(false);
        var callbacks = 0;
        Action continuation = () =>
        {
            Interlocked.Increment(ref callbacks);
            signal.Set();
        };
        var send = new byte[1];
        var receive = new byte[16 * 1024];
        for (var i = -32; i < CrossingRepeats; i++)
        {
            foreach (var late in new[] { false, true })
            {
                send[0] = unchecked((byte)i);
                var prior = Volatile.Read(ref callbacks);
                var read = stream.ReadAsync(receive.AsMemory(), token.Token);
                var awaiter = read.ConfigureAwait(false).GetAwaiter();
                Check(!awaiter.IsCompleted, "control must begin with genuinely pending read");
                if (late)
                {
                    Send(pair.Sender, send);
                    WaitFor(() => awaiter.IsCompleted, "forced late receive");
                }
                var alreadyComplete = awaiter.IsCompleted;
                var before = GC.GetAllocatedBytesForCurrentThread();
                awaiter.UnsafeOnCompleted(continuation);
                var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                if (!late)
                    Send(pair.Sender, send);
                Check(signal.WaitOne(Timeout), "control callback timeout");
                var count = awaiter.GetResult();
                var once = Volatile.Read(ref callbacks) == prior + 1;
                var correct = count == 1 && receive[0] == send[0];
                if (i >= 0)
                    rows.Add(new(late ? "late" : "early", i, bytes, alreadyComplete, once, correct));
                Check(once && correct, "control payload or callback mismatch");
            }
        }
    }

    private static void MeasureRetainedEventArgs(List<DirectRow> rows)
    {
        using var pair = new SocketPair();
        using var args = new SocketAsyncEventArgs(unsafeSuppressExecutionContextFlow: true);
        using var completion = new ReceiveCompletion(args);
        var send = new byte[1];
        var receive = new byte[16 * 1024];
        // The Completed handler is installed once, before any native IO.
        // Exactly one args instance is reused for every physical receive.
        for (var i = -Warmup; i < Repeats; i++)
        {
            foreach (var prebuffered in new[] { false, true })
            {
                send[0] = unchecked((byte)(i * 17 + (prebuffered ? 1 : 0)));
                if (prebuffered)
                {
                    Send(pair.Sender, send);
                    WaitFor(() => pair.Receiver.Available > 0, "prebuffered byte");
                }
                var prior = completion.Callbacks;
                var before = GC.GetAllocatedBytesForCurrentThread();
                args.SetBuffer(receive.AsMemory());
                var setBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                before = GC.GetAllocatedBytesForCurrentThread();
                var pending = pair.Receiver.ReceiveAsync(args);
                var startBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                if (!prebuffered)
                {
                    Check(pending, "empty socket must pend");
                    Send(pair.Sender, send);
                }
                var count = Finish(args, completion, pending);
                var callbacks = completion.Callbacks - prior;
                var correct = count == 1 && receive[0] == send[0];
                Check(correct && callbacks == (pending ? 1 : 0), "SAEA result or callback mismatch");
                if (i >= 0)
                    rows.Add(new(prebuffered ? "prebuffered" : "pending", i,
                        setBytes, startBytes, pending, callbacks, correct));
            }
        }
    }

    private static CancellationRow CancellableControl()
    {
        using var pair = new SocketPair();
        using var stream = new NetworkStream(pair.Receiver, ownsSocket: false);
        using var token = new CancellationTokenSource();
        var buffer = new byte[16 * 1024];
        var read = stream.ReadAsync(buffer.AsMemory(), token.Token);
        var pending = !read.IsCompleted;
        Check(pending, "token control must be pending");
        var task = read.AsTask();
        token.Cancel();
        bool canceled = false;
        try
        {
            _ = task.WaitAsync(Timeout).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException e) when (e.CancellationToken == token.Token)
        {
            canceled = true;
        }
        Check(canceled, "caller token did not cancel the original physical read");
        var recovered = RecoverWithTokenApi(pair, 0x61);
        return new("token-control", pending, canceled, false, recovered, false, null);
    }

    private static CancellationRow NonDestructiveAttempt(bool disposeArgs)
    {
        using var pair = new SocketPair();
        using var args = new SocketAsyncEventArgs(unsafeSuppressExecutionContextFlow: true);
        using var completion = new ReceiveCompletion(args);
        var buffer = new byte[16 * 1024];
        args.SetBuffer(buffer.AsMemory());
        var pending = pair.Receiver.ReceiveAsync(args);
        Check(pending, "negative cancellation control must pend");
        var action = disposeArgs ? "DisposeEventArgs" : "CancelConnectAsync";
        if (disposeArgs)
            args.Dispose();
        else
            Socket.CancelConnectAsync(args);

        // A negative observation is not itself proof. Then send a real byte:
        // successful completion of the very same receive proves that these
        // actions didn't cancel it. No unsafe access to its owned buffer.
        var completed = completion.Wait(NegativeObservation);
        var receivedOriginal = false;
        if (!completed)
        {
            Send(pair.Sender, new byte[] { 0x62 });
            Check(completion.Wait(Timeout), action + " did not allow original IO to finish");
            receivedOriginal = completion.Error == SocketError.Success &&
                completion.Bytes == 1 && buffer[0] == 0x62 && completion.Callbacks == 1;
        }
        var recovered = receivedOriginal && RecoverWithTokenApi(pair, 0x63);
        return new(action, pending, completed, receivedOriginal, recovered, false, null);
    }

    private static CancellationRow CloseSocketControl()
    {
        using var pair = new SocketPair();
        using var args = new SocketAsyncEventArgs(unsafeSuppressExecutionContextFlow: true);
        using var completion = new ReceiveCompletion(args);
        var buffer = new byte[16 * 1024];
        args.SetBuffer(buffer.AsMemory());
        var pending = pair.Receiver.ReceiveAsync(args);
        Check(pending, "close control must pend");
        pair.Receiver.Dispose();
        var completed = completion.Wait(Timeout);
        Check(completed && completion.Callbacks == 1, "close must physically finish the pending receive");
        Check(completion.Error != SocketError.Success || completion.Bytes == 0,
            "close cannot fabricate successful payload");
        bool rejected = false;
        try
        {
            _ = pair.Receiver.ReceiveAsync(buffer.AsMemory(), CancellationToken.None)
                .AsTask().WaitAsync(Timeout).GetAwaiter().GetResult();
        }
        catch (ObjectDisposedException)
        {
            rejected = true;
        }
        Check(rejected, "closed socket must reject a new receive");
        return new("CloseSocket", pending, completed, false, !rejected, true, null);
    }

    private static bool RecoverWithTokenApi(SocketPair pair, byte payload)
    {
        var receive = new byte[1];
        using var token = new CancellationTokenSource(Timeout);
        var task = pair.Receiver.ReceiveAsync(receive.AsMemory(), token.Token).AsTask();
        Check(!task.IsCompleted, "recovery must not read stale data");
        Send(pair.Sender, new byte[] { payload });
        return task.WaitAsync(Timeout).GetAwaiter().GetResult() == 1 && receive[0] == payload;
    }

    private static int Finish(SocketAsyncEventArgs args, ReceiveCompletion completion, bool pending)
    {
        if (pending)
        {
            Check(completion.Wait(Timeout), "SAEA completion timeout");
            Check(completion.Error == SocketError.Success, "SAEA async receive error");
            return completion.Bytes;
        }
        Check(args.SocketError == SocketError.Success, "SAEA synchronous receive error");
        return args.BytesTransferred;
    }

    private static void Send(Socket socket, byte[] payload)
    {
        Check(socket.Send(payload, SocketFlags.None) == payload.Length, "short controlled send");
    }

    private static void WaitFor(Func<bool> condition, string operation)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) >= Timeout)
                throw new TimeoutException(operation);
            Thread.Yield();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class ReceiveCompletion : IDisposable
    {
        private readonly SocketAsyncEventArgs _args;
        private readonly AutoResetEvent _signal = new(false);
        private int _callbacks;
        internal int Callbacks => Volatile.Read(ref _callbacks);
        internal SocketError Error { get; private set; }
        internal int Bytes { get; private set; }

        internal ReceiveCompletion(SocketAsyncEventArgs args)
        {
            _args = args;
            args.Completed += OnCompleted;
        }

        private void OnCompleted(object? sender, SocketAsyncEventArgs args)
        {
            Error = args.SocketError;
            Bytes = args.BytesTransferred;
            Interlocked.Increment(ref _callbacks);
            _signal.Set();
            // No generation-specific state access after publishing signal.
        }

        internal bool Wait(TimeSpan timeout) => _signal.WaitOne(timeout);

        public void Dispose()
        {
            _args.Completed -= OnCompleted;
            _signal.Dispose();
        }
    }

    private sealed class SocketPair : IDisposable
    {
        internal Socket Sender { get; }
        internal Socket Receiver { get; }

        internal SocketPair()
        {
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            Sender = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                Sender.Connect(listener.LocalEndPoint!);
                Receiver = listener.Accept();
                Sender.NoDelay = Receiver.NoDelay = true;
            }
            catch
            {
                Sender.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Receiver.Dispose();
            Sender.Dispose();
        }
    }
}
