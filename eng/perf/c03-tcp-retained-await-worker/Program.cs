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
using System.Threading.Tasks.Sources;

namespace C03RetainedAwaitEvidence;

internal static class Program
{
    private const int Repeats = 128;
    private const int Warmup = 32;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    internal static readonly AsyncLocal<string?> Ambient = new();

    private sealed record Row(string Mechanism, string Mode, int Index, long RegistrationBytes,
        bool CompletedBeforeRegistration, bool StateIsTask, bool StableState,
        bool StableCallback, bool ContextIsolated, int Subscriptions, int Consumptions,
        int Count, byte Payload, string SourceType, string StateType);

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 1)
            throw new ArgumentException("Expected report path.");
        var rows = new List<Row>(Repeats * 4);
        var checks = new List<string>();
        string? error = null;
        long coldWorkerBytes = 0;
        try
        {
            await Calibrate(rows, useRetained: false);
            await Calibrate(rows, useRetained: true);
            ValidateRows(rows);
            checks.Add("actual_socket_registration_exact");
            await VerifyPlainSocket(checks);
            await VerifyGenerationRollover(checks);
            // Directional cold receipt, not a per-RPC allocation gate.
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await using (var cold = new RetainedAwaitWorker())
                Require(await cold.Submit(new ValueTask<int>(7)) == 7, "cold worker result");
            coldWorkerBytes = GC.GetTotalAllocatedBytes(precise: true) - before;
            checks.Add("cold_start_and_join");
        }
        catch (Exception ex)
        {
            error = ex.ToString();
        }

        var status = error is null ? "RETAINED_NATIVE_AWAIT_MECHANISM_SUPPORTED" : "STOP_OR_INCONCLUSIVE";
        var groups = rows.GroupBy(r => new { r.Mechanism, r.Mode }).Select(g => new
        {
            g.Key.Mechanism, g.Key.Mode, Count = g.Count(),
            AllocatingRegistrations = g.Count(r => r.RegistrationBytes != 0),
            Bytes = g.Sum(r => r.RegistrationBytes),
            Min = g.Min(r => r.RegistrationBytes), Max = g.Max(r => r.RegistrationBytes),
            StableState = g.All(r => r.StableState),
            StableCallback = g.All(r => r.StableCallback),
            StateIsTask = g.All(r => r.StateIsTask),
            SourceTypes = g.Select(r => r.SourceType).Distinct().ToArray(),
            StateTypes = g.Select(r => r.StateType).Distinct().ToArray()
        }).ToArray();
        var report = new
        {
            Status = status, Error = error, Framework = RuntimeInformation.FrameworkDescription,
            RuntimePatch = Environment.Version.ToString(), OS = RuntimeInformation.OSDescription,
            Sockets = typeof(Socket).Assembly.FullName, RepetitionsPerCell = Repeats,
            WarmupPerCell = Warmup, ColdWorkerProcessBytesDirectional = coldWorkerBytes,
            Groups = groups, Checks = checks, Rows = rows
        };
        var path = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("Mechanism " + JsonSerializer.Serialize(new
        {
            report.Status, report.Error, report.Framework, report.RuntimePatch, report.OS,
            report.RepetitionsPerCell, report.ColdWorkerProcessBytesDirectional, report.Groups, report.Checks
        }));
        return error is null ? 0 : 2;
    }

    private static async Task Calibrate(List<Row> rows, bool useRetained)
    {
        using var pair = new TcpPair();
        using var cancellation = new CancellationTokenSource();
        var buffer = new byte[1];
        var probe = new SocketRegistrationProbe(pair.Sender);
        Ambient.Value = "caller-context-must-not-be-retained";
        await using var retained = useRetained ? new RetainedAwaitWorker() : null;
        var manual = useRetained ? null : new ManualAwaitWorker();
        try
        {
            for (var i = -Warmup; i < Repeats; i++)
            {
                foreach (var late in new[] { false, true })
                {
                    var expected = (byte)(i + (late ? 97 : 11));
                    var read = pair.Stream.ReadAsync(buffer.AsMemory(), cancellation.Token);
                    Require(!read.IsCompleted, "real TCP receive must be pending before data is sent");
                    var wrapped = probe.Wrap(read, late, expected);
                    var pending = useRetained ? retained!.Submit(wrapped) : manual!.Submit(wrapped);
                    var count = await pending.AsTask().WaitAsync(Timeout);
                    probe.WaitForReceipt();
                    Require(count == 1 && buffer[0] == expected, "payload/result mismatch");
                    Require(Ambient.Value == "caller-context-must-not-be-retained", "caller context was modified");
                    if (i >= 0)
                        rows.Add(new(useRetained ? "retained" : "manual", late ? "late" : "early", i,
                            probe.Bytes, probe.CompletedBeforeRegistration, probe.StateIsTask,
                            probe.StableState, probe.StableCallback, probe.ContextIsolated,
                            probe.Subscriptions, probe.Consumptions, count, buffer[0],
                            probe.SourceType, probe.StateType));
                }
            }
        }
        finally { Ambient.Value = null; }
    }

    private static void ValidateRows(List<Row> rows)
    {
        Require(rows.Count == Repeats * 4, "exact calibration census");
        foreach (var mechanism in new[] { "manual", "retained" })
        foreach (var mode in new[] { "early", "late" })
        {
            var group = rows.Where(r => r.Mechanism == mechanism && r.Mode == mode).ToArray();
            Require(group.Length == Repeats, "missing calibration cell");
            foreach (var row in group)
            {
                var expectedBytes = mechanism == "manual" && mode == "late" ? 32 : 0;
                Require(row.RegistrationBytes == expectedBytes &&
                    row.CompletedBeforeRegistration == (mode == "late") &&
                    row.StateIsTask == (mechanism == "retained") &&
                    row.StableState && row.StableCallback &&
                    (mechanism != "retained" || row.ContextIsolated) &&
                    row.Subscriptions == 1 && row.Consumptions == 1 && row.Count == 1 &&
                    row.Payload == (byte)(row.Index + (mode == "late" ? 97 : 11)) &&
                    row.SourceType.EndsWith("+AwaitableSocketAsyncEventArgs", StringComparison.Ordinal),
                    $"unexpected {mechanism}/{mode}/{row.Index}: {row}");
            }
        }
    }

    private static async Task VerifyPlainSocket(List<string> checks)
    {
        using var pair = new TcpPair();
        await using var worker = new RetainedAwaitWorker();
        var buffer = new byte[1];
        for (int i = 0; i < 32; i++)
        {
            using var caller = new CancellationTokenSource();
            var physical = pair.Stream.ReadAsync(buffer.AsMemory(), caller.Token);
            Require(!physical.IsCompleted, "cancel test receive must be pending");
            var pending = worker.Submit(physical);
            // Stop must not release physical ownership while the read is active.
            ExpectInvalid(() => worker.DisposeAsync());
            ExpectInvalid(() => worker.Submit(new ValueTask<int>(0)));
            caller.Cancel();
            try
            {
                _ = await pending.AsTask().WaitAsync(Timeout);
                throw new InvalidOperationException("canceled physical read returned success");
            }
            catch (OperationCanceledException ex)
            {
                Require(ex.CancellationToken == caller.Token, "caller cancellation token lost");
            }
            // The next physical read must succeed on the very same socket.
            var next = worker.Submit(pair.Stream.ReadAsync(buffer.AsMemory()));
            pair.Send((byte)i);
            Require(await next.AsTask().WaitAsync(Timeout) == 1 && buffer[0] == (byte)i,
                "cancellation failed to drain or poisoned the next read");
        }
        checks.Add("32_pending_cancellations_preserve_token_and_same_socket");
        checks.Add("overlapping_submit_and_stop_rejected_while_active");

        using (var caller = new CancellationTokenSource())
        {
            caller.Cancel();
            var canceled = worker.Submit(pair.Stream.ReadAsync(buffer.AsMemory(), caller.Token));
            try
            {
                _ = await canceled.AsTask().WaitAsync(Timeout);
                throw new InvalidOperationException("pre-canceled read returned success");
            }
            catch (OperationCanceledException ex)
            {
                Require(ex.CancellationToken == caller.Token, "pre-canceled caller token lost");
            }
        }
        checks.Add("pre_canceled_token_preserved");

        var expected = new IOException("controlled read failure");
        try
        {
            _ = await worker.Submit(ValueTask.FromException<int>(expected)).AsTask().WaitAsync(Timeout);
            throw new InvalidOperationException("fault returned success");
        }
        catch (IOException error)
        {
            Require(ReferenceEquals(error, expected), "exception identity lost");
        }
        checks.Add("fault_identity_and_worker_recovery");

        var eof = worker.Submit(pair.Stream.ReadAsync(buffer.AsMemory()));
        pair.Sender.Shutdown(SocketShutdown.Send);
        Require(await eof.AsTask().WaitAsync(Timeout) == 0, "EOF lost");
        await worker.DisposeAsync().AsTask().WaitAsync(Timeout);
        Require(worker.Lifetime.IsCompletedSuccessfully, "worker must join before release");
        ExpectInvalid(() => worker.Submit(new ValueTask<int>(0)));
        checks.Add("EOF_idle_stop_join_and_no_submit_after_stop");
    }

    private static async Task VerifyGenerationRollover(List<string> checks)
    {
        await using var worker = new RetainedAwaitWorker();
        // Immediate handoff and consumption exercise the request/result
        // rendezvous even when the consumer submits inside Publish.
        for (int i = 0; i < 70_000; i++)
            Require(await worker.Submit(new ValueTask<int>(i)).ConfigureAwait(false) == i,
                "stale or lost generation");
        await worker.DisposeAsync().AsTask().WaitAsync(Timeout);
        Require(worker.Lifetime.IsCompletedSuccessfully, "rollover worker failed to stop");
        checks.Add("70000_reentrant_generations_and_version_rollover");
    }

    private static void ExpectInvalid<T>(Func<T> call)
    {
        try { _ = call(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected ownership rejection.");
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class TcpPair : IDisposable
    {
        internal Socket Sender { get; }
        private readonly Socket _receiver;
        internal NetworkStream Stream { get; }
        private readonly byte[] _payload = new byte[1];

        internal TcpPair()
        {
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            Sender = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Sender.Connect(listener.LocalEndPoint!);
            _receiver = listener.Accept();
            Sender.NoDelay = _receiver.NoDelay = true;
            Stream = new NetworkStream(_receiver, ownsSocket: false);
        }

        internal void Send(byte value)
        {
            _payload[0] = value;
            Require(Sender.Send(_payload, SocketFlags.None) == 1, "short loopback send");
        }

        public void Dispose()
        {
            Stream.Dispose();
            _receiver.Dispose();
            Sender.Dispose();
        }
    }
}

// Diagnostic-only reflection identifies the actual socket source/token of the
// ValueTask. The compiler-provided callback and state are forwarded UNCHANGED
// to that real source. No wrapper delegate, no fake ThreadPool callback.
// Reflection, payload transmission and identity checks are outside the
// exact current-thread allocation scope. Never ship this probe.
internal sealed class SocketRegistrationProbe(Socket sender) : IValueTaskSource<int>
{
    private static readonly FieldInfo ObjectField = typeof(ValueTask<int>).GetField("_obj",
        BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException("ValueTask._obj");
    private static readonly FieldInfo TokenField = typeof(ValueTask<int>).GetField("_token",
        BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException("ValueTask._token");

    private readonly byte[] _payload = new byte[1];
    private IValueTaskSource<int> _source = null!;
    private short _token;
    private bool _late;
    private int _receipt;
    private int _subscriptions;
    private int _consumptions;
    private object? _firstState;
    private Action<object?>? _firstCallback;
    internal long Bytes { get; private set; }
    internal bool CompletedBeforeRegistration { get; private set; }
    internal bool StableState { get; private set; }
    internal bool StableCallback { get; private set; }
    internal bool StateIsTask { get; private set; }
    internal bool ContextIsolated { get; private set; }
    internal string SourceType { get; private set; } = "";
    internal string StateType { get; private set; } = "";
    internal int Subscriptions => Volatile.Read(ref _subscriptions);
    internal int Consumptions => Volatile.Read(ref _consumptions);

    internal ValueTask<int> Wrap(ValueTask<int> read, bool late, byte payload)
    {
        object boxed = read;
        _source = ObjectField.GetValue(boxed) as IValueTaskSource<int>
            ?? throw new InvalidOperationException("Expected the actual socket ValueTask source.");
        _token = (short)(TokenField.GetValue(boxed) ?? throw new InvalidOperationException("Missing token."));
        SourceType = _source.GetType().FullName ?? "";
        Program.Require(SourceType.EndsWith("+AwaitableSocketAsyncEventArgs", StringComparison.Ordinal),
            "unexpected runtime receive source");
        Program.Require(_source.GetStatus(_token) == ValueTaskSourceStatus.Pending,
            "source must be pending before registration");
        _late = late;
        _payload[0] = payload;
        Volatile.Write(ref _receipt, 0);
        Volatile.Write(ref _subscriptions, 0);
        Volatile.Write(ref _consumptions, 0);
        return new(this, _token);
    }

    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _source.GetStatus(token);

    int IValueTaskSource<int>.GetResult(short token)
    {
        Interlocked.Increment(ref _consumptions);
        return _source.GetResult(token);
    }

    void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state,
        short token, ValueTaskSourceOnCompletedFlags flags)
    {
        Interlocked.Increment(ref _subscriptions);
        Program.Require(token == _token && flags == ValueTaskSourceOnCompletedFlags.None,
            "unexpected token or continuation flags");
        Program.Require(_source.GetStatus(token) == ValueTaskSourceStatus.Pending,
            "receive completed before forced crossing");
        var late = _late;
        var source = _source;
        if (late)
        {
            Send();
            var start = Stopwatch.GetTimestamp();
            while (source.GetStatus(token) == ValueTaskSourceStatus.Pending)
            {
                if (Stopwatch.GetElapsedTime(start) >= Program.Timeout)
                    throw new TimeoutException("forced TCP completion did not arrive");
                Thread.Yield();
            }
        }

        CompletedBeforeRegistration = source.GetStatus(token) != ValueTaskSourceStatus.Pending;
        _firstState ??= state;
        _firstCallback ??= continuation;
        StateIsTask = state is Task;
        StableState = ReferenceEquals(state, _firstState);
        StableCallback = ReferenceEquals(continuation, _firstCallback);
        StateType = state?.GetType().FullName ?? "";
        ContextIsolated = Program.Ambient.Value is null;
        var before = GC.GetAllocatedBytesForCurrentThread();
        source.OnCompleted(continuation, state, token, flags);
        Bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        // A late callback can already be running on another thread. Publish
        // the complete measurement before allowing the driver to reuse us.
        Volatile.Write(ref _receipt, 1);
        if (!late)
            Send();
    }

    internal void WaitForReceipt()
    {
        var start = Stopwatch.GetTimestamp();
        while (Volatile.Read(ref _receipt) != 1)
        {
            if (Stopwatch.GetElapsedTime(start) >= Program.Timeout)
                throw new TimeoutException("missing registration receipt");
            Thread.Yield();
        }
    }

    private void Send()
    {
        Program.Require(sender.Send(_payload, SocketFlags.None) == 1, "short loopback send");
    }
}
