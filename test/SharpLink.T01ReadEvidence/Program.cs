using System.IO.Pipelines;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.T01ReadEvidence;

internal static class Program
{
    private const int Warmup = 12_000;
    private const int Measured = 40_000;
    private static readonly CancellationToken WriterToken = CancellationToken.None;

    private static async Task Main(string[] args)
    {
        if (Environment.Version.Major != 10)
            throw new InvalidOperationException("The diagnostic requires .NET 10.");

        if (args is ["measure", "none" or "cancelable"])
        {
            await MeasureAsync(args[1]);
            return;
        }

        if (args is ["control", "caller-cancel" or "cancel-pending" or "eof" or "release"])
        {
            await ControlAsync(args[1]);
            Console.WriteLine(JsonSerializer.Serialize(new { control = args[1], outcome = "PASS" }));
            return;
        }

        throw new ArgumentException("Use measure none|cancelable or control caller-cancel|cancel-pending|eof|release.");
    }

    private static async Task MeasureAsync(string mode)
    {
        // No timer and no cancellation in either timed-independent allocation window.
        // A single reusable, uncanceled source exists only for the cancelable-reader arm.
        using var source = mode == "cancelable" ? new CancellationTokenSource() : null;
        var readerToken = source?.Token ?? CancellationToken.None;
        var pair = await Pair.OpenAsync();
        int warmupReads = 0, pendingReads = 0;
        long before = 0, afterReads = 0;
        try
        {
            warmupReads = await ReadRecordsAsync(pair, Warmup, readerToken);
            before = GC.GetTotalAllocatedBytes(precise: true);
            pendingReads = await ReadRecordsAsync(pair, Measured, readerToken);
            afterReads = GC.GetTotalAllocatedBytes(precise: true);
            Require(warmupReads == Warmup && pendingReads == Measured && !readerToken.IsCancellationRequested,
                "Not every requested read was proven pending and consumed with an uncanceled token.");
        }
        finally
        {
            await pair.DisposeAsync();
        }
        var afterCleanup = GC.GetTotalAllocatedBytes(precise: true);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode,
            pid = Environment.ProcessId,
            runtime = RuntimeInformation.FrameworkDescription,
            runtimeAssembly = typeof(SharedMemoryPipeReader).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            os = RuntimeInformation.OSDescription,
            serverGc = GCSettings.IsServerGC,
            readerCanBeCanceled = readerToken.CanBeCanceled,
            readerCancellationRequested = readerToken.IsCancellationRequested,
            writerCanBeCanceled = WriterToken.CanBeCanceled,
            warmupExpected = Warmup,
            pendingWarmupReads = warmupReads,
            measuredExpected = Measured,
            pendingAndConsumedReads = pendingReads,
            allocationBefore = before,
            allocationAfterReads = afterReads,
            allocationAfterCleanup = afterCleanup,
            allocatedBytes = afterReads - before,
            teardownAndRemainderBytes = afterCleanup - afterReads
        }));
    }

    private static async Task ControlAsync(string control)
    {
        await using var pair = await Pair.OpenAsync();
        var reader = pair.Reader;
        switch (control)
        {
            case "caller-cancel":
                using (var source = new CancellationTokenSource())
                {
                    var pending = StartPending(reader, source.Token);
                    source.Cancel();
                    try
                    {
                        _ = await pending;
                        throw new InvalidOperationException("Pending read completed without caller cancellation.");
                    }
                    catch (OperationCanceledException ex) when (ex.CancellationToken == source.Token)
                    {
                    }

                    _ = await ReadRecordsAsync(pair, 1, CancellationToken.None);
                    using var rearmed = new CancellationTokenSource();
                    _ = await ReadRecordsAsync(pair, 1, rearmed.Token);
                }
                break;
            case "cancel-pending":
                var locallyCanceled = StartPending(reader, CancellationToken.None);
                reader.CancelPendingRead();
                var canceled = await locallyCanceled;
                Require(canceled.IsCanceled && !canceled.IsCompleted && canceled.Buffer.IsEmpty,
                    "CancelPendingRead did not return an empty canceled result.");
                reader.AdvanceTo(canceled.Buffer.End);
                _ = await ReadRecordsAsync(pair, 2, CancellationToken.None);
                break;
            case "eof":
                var closing = StartPending(reader, CancellationToken.None);
                await pair.Writer.CompleteAsync();
                var eof = await closing;
                Require(eof.IsCompleted && !eof.IsCanceled && eof.Buffer.IsEmpty,
                    "Pending read did not observe clean peer EOF.");
                reader.AdvanceTo(eof.Buffer.End);
                break;
            case "release":
                var ownedRead = StartPending(reader, CancellationToken.None);
                ValidateFlush(await WriteByte(pair.Writer, 42));
                var owned = await ownedRead;
                ValueTask close = default;
                try
                {
                    ValidateByte(owned, 42);
                    close = reader.CompleteAsync();
                    Require(!close.IsCompleted, "Reader completion returned while a buffer was still owned.");
                }
                finally
                {
                    reader.AdvanceTo(owned.Buffer.End);
                }
                await close;
                break;
        }
    }

    private static async Task<int> ReadRecordsAsync(Pair pair, int count, CancellationToken readerToken)
    {
        var consumed = 0;
        for (var i = 0; i < count; i++)
        {
            var pending = StartPending(pair.Reader, readerToken);
            var value = unchecked((byte)i);
            ValidateFlush(await WriteByte(pair.Writer, value));
            var read = await pending; // Single consumer; never inspect this ValueTask after await.
            try { ValidateByte(read, value); }
            finally { pair.Reader.AdvanceTo(read.Buffer.End); }
            consumed++;
        }
        return consumed;
    }

    private static ValueTask<ReadResult> StartPending(SharedMemoryPipeReader reader, CancellationToken readerToken)
    {
        var pending = reader.ReadAsync(readerToken);
        Require(!pending.IsCompleted && reader.HasPendingDataWait, "The empty reader did not arm a live data wait.");
        return pending;
    }

    private static ValueTask<FlushResult> WriteByte(PipeWriter writer, byte value)
    {
        writer.GetSpan(1)[0] = value;
        writer.Advance(1);
        return writer.FlushAsync(WriterToken); // Identical on every reader-token arm and product.
    }

    private static void ValidateFlush(FlushResult flush) =>
        Require(!flush.IsCanceled && !flush.IsCompleted, "Peer did not flush one byte on an open direction.");

    private static void ValidateByte(ReadResult read, byte value) =>
        Require(!read.IsCanceled && !read.IsCompleted && read.Buffer.Length == 1 &&
                read.Buffer.FirstSpan[0] == value, "Pending read did not return the exact published byte.");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class Pair(
        SharedMemoryServerTransportListener listener, SharedMemoryClientTransportFactory factory,
        ITransportConnection client, ITransportConnection server) : IAsyncDisposable
    {
        internal SharedMemoryPipeReader Reader { get; } = (SharedMemoryPipeReader)client.Input;
        internal PipeWriter Writer { get; } = server.Output;

        internal static async Task<Pair> OpenAsync()
        {
            var name = $"t01-{Guid.NewGuid():N}";
            var options = new SharedMemoryTransportOptions
            {
                CapacityPerDirectionBytes = 64 * 1024,
                SpinCount = 0,  // No #1003 short-spin behavior in either arm.
                HandshakeTimeout = TimeSpan.FromSeconds(5)
            };
            var listener = new SharedMemoryServerTransportListener(name, options);
            var factory = new SharedMemoryClientTransportFactory(name, options);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var accept = listener.AcceptAsync(deadline.Token).AsTask();
            ITransportConnection? client = null;
            ITransportConnection? server = null;
            try
            {
                client = await factory.ConnectAsync(deadline.Token);
                server = await accept;
                return new Pair(listener, factory, client, server);
            }
            catch
            {
                deadline.Cancel();
                await using var listenerScope = listener;
                await using var factoryScope = factory;
                await using var clientScope = client;
                if (server is not null)
                    await server.DisposeAsync();
                else
                {
                    try { await (await accept).DisposeAsync(); }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                }
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await using var listenerScope = listener;
            await using var factoryScope = factory;
            await using var clientScope = client;
            await server.DisposeAsync();
        }
    }
}
