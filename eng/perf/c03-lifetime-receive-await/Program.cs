using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace C03LifetimeReceiveAwait;

internal static class Program
{
    private const int CrossingRepeats = 128;
    private const int SocketRepeats = 4096;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed record CrossingRow(string Mode, int Index, bool Late, long RegistrationBytes,
        bool AlreadyCompleted, bool SameWorkerTask, bool SameRegistrationState, bool SameCallback,
        string StateType, int Result, bool ConsumedExactlyOnce);
    private sealed record SocketRow(string Mode, int Index, long ReadStartBytes, long SubmitBytes,
        bool InitiallyPending, bool CompleteAtSubmit, bool CorrectPayload);

    public static int Main(string[] args)
    {
        if (args.Length != 1)
            throw new ArgumentException("Pass the raw JSON receipt path.");

        var crossing = new List<CrossingRow>();
        var socket = new List<SocketRow>();
        var cancellations = 0;
        string? error = null;
        try
        {
            MeasureCrossing(crossing, workerMode: false);
            MeasureCrossing(crossing, workerMode: true);
            MeasureRealSocket(socket, ref cancellations);
        }
        catch (Exception ex)
        {
            error = ex.ToString();
        }

        var groups = crossing.GroupBy(r => (r.Mode, r.Late)).Select(g => new
        {
            g.Key.Mode, g.Key.Late, Count = g.Count(),
            Bytes = g.GroupBy(r => r.RegistrationBytes).ToDictionary(h => h.Key, h => h.Count()),
            SameWorkerTask = g.All(r => r.SameWorkerTask),
            SameState = g.All(r => r.SameRegistrationState),
            SameCallback = g.All(r => r.SameCallback),
            StateTypes = g.Select(r => r.StateType).Distinct().ToArray(),
            Valid = g.All(r => r.AlreadyCompleted == r.Late && r.ConsumedExactlyOnce)
        }).ToArray();

        var socketGroups = socket.GroupBy(r => r.Mode).Select(g => new
        {
            Mode = g.Key, Count = g.Count(),
            ReadStartBytes = g.GroupBy(r => r.ReadStartBytes).ToDictionary(h => h.Key, h => h.Count()),
            SubmitBytes = g.GroupBy(r => r.SubmitBytes).ToDictionary(h => h.Key, h => h.Count()),
            Correct = g.All(r => r.CorrectPayload && r.InitiallyPending),
            CompleteAtSubmit = g.Count(r => r.CompleteAtSubmit)
        }).ToArray();

        var controlValid = crossing.Count == CrossingRepeats * 4 && groups.Length == 4 &&
            groups.All(g => g.Count == CrossingRepeats && g.Valid && g.SameCallback && g.SameState) &&
            crossing.All(r => r.RegistrationBytes ==
                (r.Mode == "manual" && r.Late ? 32 : 0)) &&
            crossing.Where(r => r.Mode == "worker").All(r => r.SameWorkerTask);
        var socketValid = socket.Count == SocketRepeats * 2 && socketGroups.Length == 2 &&
            socketGroups.All(g => g.Count == SocketRepeats && g.Correct) &&
            socket.Where(r => r.Mode == "completed-before-submit").All(r => r.CompleteAtSubmit) &&
            cancellations == 64;

        var status = error is null && controlValid && socketValid
            ? "LIFETIME_AWAIT_MECHANISM_SUPPORTED"
            : "INCONCLUSIVE";
        var summary = new
        {
            Status = status, Error = error, Framework = RuntimeInformation.FrameworkDescription,
            RuntimePatch = Environment.Version.ToString(), OS = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            CrossingControlValid = controlValid, SocketCorrectnessValid = socketValid,
            CancellationRecoveryCases = cancellations, Crossing = groups, Socket = socketGroups
        };
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        var path = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Summary = summary, CrossingRows = crossing, SocketRows = socket
        }, options) + Environment.NewLine);
        Console.WriteLine("LifetimeAwait " + JsonSerializer.Serialize(summary));
        return status == "LIFETIME_AWAIT_MECHANISM_SUPPORTED" ? 0 : 2;
    }

    private static void MeasureCrossing(List<CrossingRow> rows, bool workerMode)
    {
        using var source = new CrossingSource();
        using var worker = new LifetimeAwaitWorker();
        using var done = new AutoResetEvent(false);
        int callbacks = 0;
        Action manualContinuation = () =>
        {
            Interlocked.Increment(ref callbacks);
            done.Set();
        };
        object? firstState = null;
        Action<object?>? firstCallback = null;

        for (var i = -64; i < CrossingRepeats; i++)
        {
            foreach (var late in new[] { false, true })
            {
                var expected = unchecked(i * 2 + (late ? 1 : 0));
                var read = source.Arm(expected, late);
                var beforeCallbacks = Volatile.Read(ref callbacks);
                var awaiter = read.ConfigureAwait(false).GetAwaiter();
                if (workerMode)
                    worker.Submit(read);
                else
                {
                    // The same controlled GetStatus-to-OnCompleted crossing is
                    // exercised by both modes. This manual action is cached.
                    Check(!awaiter.IsCompleted, "control must observe pending");
                    awaiter.UnsafeOnCompleted(manualContinuation);
                }

                Check(source.WaitRegistered(), "source registration timeout");
                firstState ??= source.RegistrationState;
                firstCallback ??= source.RegistrationCallback;
                var sameState = ReferenceEquals(firstState, source.RegistrationState);
                var sameCallback = ReferenceEquals(firstCallback, source.RegistrationCallback);
                var sameTask = workerMode && ReferenceEquals(worker.LifetimeTask, source.RegistrationState);
                var alreadyCompleted = source.CompletedAtRegistration;
                var bytes = source.RegistrationBytes;
                var type = source.RegistrationState?.GetType().FullName ?? "(null)";
                if (!late)
                    source.Complete();

                int result;
                if (workerMode)
                    result = worker.JoinResult();
                else
                {
                    Check(done.WaitOne(Timeout), "manual callback timeout");
                    result = awaiter.GetResult();
                    Check(Volatile.Read(ref callbacks) == beforeCallbacks + 1, "duplicate manual callback");
                }
                var once = source.Consumed == 1;
                Check(result == expected && once, "wrong or duplicate controlled read result");
                if (i >= 0)
                    rows.Add(new(workerMode ? "worker" : "manual", i, late, bytes,
                        alreadyCompleted, sameTask, sameState, sameCallback, type, result, once));
            }
        }
    }

    private static void MeasureRealSocket(List<SocketRow> rows, ref int cancellationCases)
    {
        using var sockets = new SocketPair();
        using var stream = new NetworkStream(sockets.Receiver, ownsSocket: false);
        using var worker = new LifetimeAwaitWorker();
        using var steadyToken = new CancellationTokenSource();
        var payload = new byte[1];
        var buffer = new byte[16 * 1024];

        for (var i = -256; i < SocketRepeats; i++)
        {
            foreach (var completedBeforeSubmit in new[] { false, true })
            {
                payload[0] = unchecked((byte)(i * 17 + (completedBeforeSubmit ? 1 : 0)));
                var before = GC.GetAllocatedBytesForCurrentThread();
                var read = stream.ReadAsync(buffer.AsMemory(), steadyToken.Token);
                var readBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                var pending = !read.IsCompleted;
                Check(pending, "physical read must be pending before peer send");
                if (completedBeforeSubmit)
                {
                    Send(sockets.Sender, payload);
                    var start = Stopwatch.GetTimestamp();
                    while (!read.IsCompleted)
                    {
                        if (Stopwatch.GetElapsedTime(start) >= Timeout)
                            throw new TimeoutException("completed-before-submit receive");
                        Thread.Yield();
                    }
                }

                var completeAtSubmit = read.IsCompleted;
                before = GC.GetAllocatedBytesForCurrentThread();
                worker.Submit(read);
                var submitBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                if (!completedBeforeSubmit)
                    Send(sockets.Sender, payload);
                var count = worker.JoinResult();
                var correct = count == 1 && buffer[0] == payload[0];
                Check(correct, "incorrect socket payload");
                if (i >= 0)
                    rows.Add(new(completedBeforeSubmit ? "completed-before-submit" : "pending-at-submit",
                        i, readBytes, submitBytes, pending, completeAtSubmit, correct));
            }
        }

        for (var i = 0; i < 64; i++)
        {
            using var caller = new CancellationTokenSource();
            var read = stream.ReadAsync(buffer.AsMemory(), caller.Token);
            Check(!read.IsCompleted, "cancel control must begin with pending physical read");
            worker.Submit(read);
            caller.Cancel();
            bool canceled = false;
            try
            {
                _ = worker.JoinResult();
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == caller.Token)
            {
                canceled = true;
            }
            Check(canceled, "physical cancellation did not preserve caller token");

            // JoinResult consumed the canceled socket ValueTask. It is now
            // legal to reuse the buffer and receive again on the same socket.
            payload[0] = unchecked((byte)i);
            var recovery = stream.ReadAsync(buffer.AsMemory(), steadyToken.Token);
            Check(!recovery.IsCompleted, "stale data after cancellation");
            worker.Submit(recovery);
            Send(sockets.Sender, payload);
            Check(worker.JoinResult() == 1 && buffer[0] == payload[0], "same socket recovery failed");
            cancellationCases++;
        }
    }

    // A deliberately controlled source; ManualResetValueTaskSourceCore is also
    // the core used by .NET Socket's AwaitableSocketAsyncEventArgs. GetStatus
    // observes pending, then completes before returning that observation.
    // This deterministically creates the ordinary status/register race without
    // private runtime access or a custom awaiter that disables the stock builder.
    private sealed class CrossingSource : IValueTaskSource<int>, IDisposable
    {
        private ManualResetValueTaskSourceCore<int> _core;
        private readonly AutoResetEvent _registered = new(false);
        private bool _forceLate;
        private int _expected;
        private int _consumed;
        internal int Consumed => Volatile.Read(ref _consumed);
        internal long RegistrationBytes { get; private set; }
        internal bool CompletedAtRegistration { get; private set; }
        internal object? RegistrationState { get; private set; }
        internal Action<object?>? RegistrationCallback { get; private set; }

        internal ValueTask<int> Arm(int expected, bool late)
        {
            _core.Reset();
            _expected = expected;
            _forceLate = late;
            _consumed = 0;
            RegistrationBytes = -1;
            RegistrationState = null;
            RegistrationCallback = null;
            return new(this, _core.Version);
        }

        internal void Complete() => _core.SetResult(_expected);
        internal bool WaitRegistered() => _registered.WaitOne(Timeout);

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token)
        {
            var status = _core.GetStatus(token);
            if (_forceLate && status == ValueTaskSourceStatus.Pending)
            {
                _forceLate = false;
                _core.SetResult(_expected);
            }
            return status;
        }

        int IValueTaskSource<int>.GetResult(short token)
        {
            var result = _core.GetResult(token);
            Interlocked.Increment(ref _consumed);
            return result;
        }

        void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state,
            short token, ValueTaskSourceOnCompletedFlags flags)
        {
            var complete = _core.GetStatus(token) != ValueTaskSourceStatus.Pending;
            Check(flags == ValueTaskSourceOnCompletedFlags.None, "configured await required");
            var before = GC.GetAllocatedBytesForCurrentThread();
            _core.OnCompleted(continuation, state, token, flags);
            RegistrationBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            CompletedAtRegistration = complete;
            RegistrationState = state;
            RegistrationCallback = continuation;
            // Coordinator must join both this registration and result before
            // resetting. The late continuation can already have run.
            _registered.Set();
        }

        public void Dispose() => _registered.Dispose();
    }

    // Not a shipping PipeReader. The coordinator issues exactly one read and
    // transfers its ValueTask to this single lifetime task. No receive-ahead.
    // The channel is only the experimental command handoff; its costs are
    // separate from the exact controlled OnCompleted extent.
    private sealed class LifetimeAwaitWorker : IDisposable
    {
        private readonly Channel<ValueTask<int>> _commands = Channel.CreateUnbounded<ValueTask<int>>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = true
            });
        private readonly AutoResetEvent _done = new(false);
        private readonly Task _task;
        private Exception? _failure;
        private int _result;
        private bool _submitted;
        internal Task LifetimeTask => _task;

        internal LifetimeAwaitWorker() => _task = RunAsync();

        internal void Submit(ValueTask<int> read)
        {
            Check(!_submitted, "overlapping demand");
            _submitted = true;
            Check(_commands.Writer.TryWrite(read), "worker not accepting demand");
        }

        internal int JoinResult()
        {
            Check(_submitted && _done.WaitOne(Timeout), "worker result timeout");
            _submitted = false;
            var failure = _failure;
            var result = _result;
            _failure = null;
            if (failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            return result;
        }

        private async Task RunAsync()
        {
            while (await _commands.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_commands.Reader.TryRead(out var read))
                {
                    int result = 0;
                    Exception? failure = null;
                    try
                    {
                        // Use the compiler's normal task builder and configured
                        // ValueTask await. Do NOT replace with an Action callback.
                        result = await read.ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        failure = error;
                    }
                    read = default;
                    _result = result;
                    _failure = failure;
                    _done.Set();
                }
            }
        }

        public void Dispose()
        {
            _commands.Writer.TryComplete();
            // On a successful test there is no outstanding physical operation.
            // A timeout on a failed run stays a failure; no fabricated completion.
            _task.WaitAsync(Timeout).GetAwaiter().GetResult();
            _done.Dispose();
        }
    }

    private static void Send(Socket socket, byte[] bytes)
        => Check(socket.Send(bytes, SocketFlags.None) == bytes.Length, "short test send");

    private static void Check(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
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
