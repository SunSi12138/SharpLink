using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

internal static class Program
{
    private static int Main(string[] args)
    {
        Options? parsedOptions = null;
        Sample[]? capturedSamples = null;
        try
        {
#if DEBUG
            throw new InvalidOperationException("Build this evidence probe in Release.");
#else
            var options = Options.Parse(args);
            parsedOptions = options;
            // One worker makes the suspension oracle deterministic: the completion work
            // queued by OnCompleted cannot run until the pump's entire current call stack
            // returns, including the outer progress-drain helper. This is an isolated
            // fixture, not a recommendation to constrain an application's thread pool.
            ThreadPool.GetMinThreads(out _, out var minimumIo);
            ThreadPool.GetMaxThreads(out _, out var maximumIo);
            Require(ThreadPool.SetMinThreads(1, minimumIo) && ThreadPool.SetMaxThreads(1, maximumIo),
                "Could not establish the single-worker suspension profile.");

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.Output))!);
            using var process = Process.GetCurrentProcess();
            using var fixture = new Fixture(options);
            var samples = new Sample[options.Samples];
            capturedSamples = samples;
            var warmup = fixture.Measure(options.Warmup, process);
            Require(warmup.LifecycleReceipt == "PASS", $"Warm-up validation failed: {warmup}");
            for (var index = 0; index < samples.Length; index++)
            {
                samples[index] = fixture.Measure(options.Operations, process);
                Require(samples[index].LifecycleReceipt == "PASS", $"Sample validation failed: {samples[index]}");
            }

            var assembly = typeof(SharpLinkRuntimeContext).Assembly;
            var metadata = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
            var report = new
            {
                schema = "sharplink-send-pump-paired-evidence-v1",
                options.Label,
                options.Revision,
                options.Kind,
                options.Mode,
                options.Warmup,
                options.InjectBytes,
                scope = "one session; LowLatency; one reusable 23-byte frame; artificial PipeWriter; full per-operation idle drain",
                interpretation = "Raw whole-process allocation and fixture timing; no harness subtraction; not an end-to-end RPC or production throughput qualification.",
                pendingOracle = "OnCompleted queues completion onto the only worker; both pending helper call stacks unwind before completion can execute.",
                runtime = RuntimeInformation.FrameworkDescription,
                runtimeVersion = Environment.Version.ToString(),
                os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                processorCount = Environment.ProcessorCount,
                processorModel = GetProcessorModel(),
                workerMaximum = 1,
                serverGc = GCSettings.IsServerGC,
                gcLatencyMode = GCSettings.LatencyMode.ToString(),
                tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
                tieredPgo = Environment.GetEnvironmentVariable("DOTNET_TieredPGO"),
                sdk = metadata.FirstOrDefault(static item => item.Key == "ProbeSdkVersion")?.Value,
                targetFramework = metadata.FirstOrDefault(static item => item.Key == "ProbeTargetFramework")?.Value,
                runtimeAssemblyPath = assembly.Location,
                runtimeAssemblyVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                runtimeAssemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
                helperBuilders = new
                {
                    flush = BuilderFor("FlushAndReleaseAsync"),
                    progressDrain = BuilderFor("DrainProgressQueueAsync")
                },
                stopwatchFrequency = Stopwatch.Frequency,
                samples
            };
            File.WriteAllText(options.Output, JsonSerializer.Serialize(report, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true
            }) + Environment.NewLine);
            Console.WriteLine($"Recorded {samples.Length} valid {options.Kind}/{options.Mode} samples: {options.Output}");
            return 0;
#endif
        }
        catch (Exception exception)
        {
            if (parsedOptions is not null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(parsedOptions.Output))!);
                    File.WriteAllText(parsedOptions.Output, JsonSerializer.Serialize(new
                    {
                        schema = "sharplink-send-pump-paired-evidence-v1",
                        receipt = "FAIL",
                        options = parsedOptions,
                        samples = capturedSamples,
                        error = exception.ToString()
                    }, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
                }
                catch (Exception reportError)
                {
                    Console.Error.WriteLine(reportError);
                }
            }
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static string? BuilderFor(string method)
        => typeof(RpcSession).GetNestedType("SendPump", BindingFlags.NonPublic)!
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetCustomAttribute<AsyncMethodBuilderAttribute>()?.BuilderType.FullName;

    private static string GetProcessorModel()
    {
        if (File.Exists("/proc/cpuinfo"))
        {
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("model name", StringComparison.Ordinal))
                    return line[(line.IndexOf(':') + 1)..].Trim();
            }
        }
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unavailable";
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record Options(string Kind, string Mode, int Operations, int Warmup,
        int Samples, int InjectBytes, string Label, string Revision, string Output)
    {
        internal static Options Parse(string[] args)
        {
            string kind = "normal", mode = "pending", label = "unlabelled", revision = "unspecified";
            string output = "send-pump-evidence.json";
            int operations = 10_000, warmup = 4096, samples = 5, injectBytes = 0;
            for (var index = 0; index < args.Length; index += 2)
            {
                if (index + 1 >= args.Length)
                    throw new ArgumentException($"Missing value for {args[index]}.");
                var value = args[index + 1];
                switch (args[index])
                {
                    case "--kind": kind = value; break;
                    case "--mode": mode = value; break;
                    case "--operations": operations = int.Parse(value); break;
                    case "--warmup": warmup = int.Parse(value); break;
                    case "--samples": samples = int.Parse(value); break;
                    case "--inject-bytes": injectBytes = int.Parse(value); break;
                    case "--label": label = value; break;
                    case "--revision": revision = value; break;
                    case "--output": output = value; break;
                    default: throw new ArgumentException($"Unknown option {args[index]}.");
                }
            }
            Require(kind is "normal" or "progress", "--kind must be normal or progress.");
            Require(mode is "sync" or "pending", "--mode must be sync or pending.");
            Require(operations > 0 && warmup > 0 && samples > 0 && injectBytes >= 0,
                "Counts must be positive; --inject-bytes must be nonnegative.");
            return new(kind, mode, operations, warmup, samples, injectBytes, label, revision, output);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Options _options;
        private readonly SharpLinkRuntimeContext _context;
        private readonly Pipe _input = new();
        private readonly ProbeWriter _output;
        private readonly ReusableFrame _frame;
        private readonly RpcSession _session;
        private readonly DrainBarrier _barrier;
        private readonly long[] _latencies;

        internal Fixture(Options options)
        {
            _options = options;
            _context = new SharpLinkRuntimeContextBuilder()
                .Configure(static configuration => configuration.PerformanceProfile = SharpLinkPerformanceProfile.LowLatency)
                .Build(includeGeneratedAssemblyCatalog: false);
            _output = new ProbeWriter(options.Mode == "pending");
            _frame = new ReusableFrame(options.Kind == "progress");
            _session = new RpcSession(new ProbeTransport(_input.Reader, _output),
                new RpcSessionCreationOptions(RpcSessionRole.Client, _context));
            Require(_session.TryCompleteHandshake(new NegotiatedSessionOptions(
                    ProtocolV2Constants.MinorVersion, ProtocolV2Capabilities.None,
                    _context.Protocol.MaxFramePayloadBytes,
                    _context.FlowControl.StreamReceiveWindowBytes,
                    _context.FlowControl.ConnectionReceiveWindowBytes)),
                "The fixture could not complete its handshake.");
            _barrier = new DrainBarrier(_session, _output);
            _latencies = new long[Math.Max(options.Operations, options.Warmup)];
        }

        internal Sample Measure(int operations, Process process)
        {
            // All permanent workers, owners, source cores and the latency array exist
            // before the count. Warm-up follows exactly the same send/drain path.
            var before = Capture();
            var cpuBefore = process.TotalProcessorTime;
            var bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
            var start = Stopwatch.GetTimestamp();
            for (var index = 0; index < operations; index++)
            {
                var operationStart = Stopwatch.GetTimestamp();
                _session.SendPacket(_frame);
                _barrier.WaitForPhysicalIdle();
                if (_options.InjectBytes != 0)
                    Inject(_options.InjectBytes);
                _latencies[index] = Stopwatch.GetTimestamp() - operationStart;
            }
            var end = Stopwatch.GetTimestamp();
            var bytesAfter = GC.GetTotalAllocatedBytes(precise: true);
            var cpuAfter = process.TotalProcessorTime;
            var after = Capture();
            var delta = after.Subtract(before);
            var pending = _options.Mode == "pending" ? operations : 0;
            var valid = delta.Flushes == operations && delta.Returns == operations &&
                    delta.Registrations == pending && delta.Consumptions == pending &&
                    delta.CompletionCallbacks == pending && _output.ActivePublishers == 0 &&
                    _output.OutstandingSources == 0 && _session.QueuedSendBytes == 0 &&
                    _session.HasPendingSendPumpIdleWait && bytesAfter >= bytesBefore &&
                    (_options.InjectBytes == 0 ||
                     bytesAfter - bytesBefore >= (long)operations * _options.InjectBytes);

            // Sorting, report construction, CPU formatting and console/file I/O stay
            // outside the allocation window. Every raw total is retained, without deduction.
            var sorted = new long[operations];
            Array.Copy(_latencies, sorted, operations);
            Array.Sort(sorted);
            var elapsedSeconds = (double)(end - start) / Stopwatch.Frequency;
            return new(operations, bytesBefore, bytesAfter, bytesAfter - bytesBefore,
                (double)(bytesAfter - bytesBefore) / operations, end - start, elapsedSeconds,
                cpuAfter.Ticks - cpuBefore.Ticks, (cpuAfter - cpuBefore).TotalSeconds,
                operations / elapsedSeconds, Percentile(sorted, 0.50), Percentile(sorted, 0.95),
                Percentile(sorted, 0.99), (double)sorted[0] * 1e9 / Stopwatch.Frequency,
                (double)sorted[^1] * 1e9 / Stopwatch.Frequency, before, after, delta,
                valid ? "PASS" : "FAIL");
        }

        private Counters Capture()
            => new(_output.Flushes, _output.Registrations, _output.Consumptions,
                _output.CompletionCallbacks, _frame.Returns, _barrier.Executions);

        private static double Percentile(long[] sorted, double percentile)
        {
            var position = percentile * (sorted.Length - 1);
            var lower = (int)position;
            var upper = Math.Min(lower + 1, sorted.Length - 1);
            return (sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower)) *
                   1e9 / Stopwatch.Frequency;
        }

        public void Dispose()
        {
            _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _input.Writer.Complete();
            _barrier.Dispose();
            _frame.ReleaseBackingBuffer();
            _context.Dispose();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Inject(int bytes) => GC.KeepAlive(new byte[bytes]);
    }

    private readonly record struct Counters(long Flushes, long Registrations, long Consumptions,
        long CompletionCallbacks, long Returns, long BarrierExecutions)
    {
        internal Counters Subtract(Counters previous)
            => new(Flushes - previous.Flushes, Registrations - previous.Registrations,
                Consumptions - previous.Consumptions, CompletionCallbacks - previous.CompletionCallbacks,
                Returns - previous.Returns, BarrierExecutions - previous.BarrierExecutions);
    }

    private sealed record Sample(int Operations, long AllocationStart, long AllocationEnd,
        long TotalAllocatedBytes, double BytesPerOperation, long ElapsedStopwatchTicks,
        double ElapsedSeconds, long CpuTimeTicks, double CpuSeconds, double OperationsPerSecond,
        double P50Nanoseconds, double P95Nanoseconds, double P99Nanoseconds,
        double MinimumNanoseconds, double MaximumNanoseconds,
        Counters Before, Counters After, Counters Delta, string LifecycleReceipt);

    private sealed class ReusableFrame : IRpcByteBufferWriter
    {
        private readonly PooledByteBufferWriter _inner = new();
        private long _returns;

        internal ReusableFrame(bool progress)
        {
            using (this.BeginPacketScope(progress ? ProtocolV2FrameType.Ping : ProtocolV2FrameType.Response,
                       ProtocolV2FrameFlags.None, progress ? 0UL : 1UL))
            {
                GetSpan(8)[..8].Clear();
                Advance(8);
            }
        }

        // The fixture owns one immutable frame and only resubmits it after the pump
        // returns it and reaches physical idle. No owner escapes this single-slot profile.
        internal long Returns => Interlocked.Read(ref _returns);
        internal void ReleaseBackingBuffer() => _inner.Dispose();
        public void Dispose() => Interlocked.Increment(ref _returns);
        public int WrittenCount => _inner.WrittenCount;
        public ReadOnlyMemory<byte> WrittenMemory => _inner.WrittenMemory;
        public Span<byte> WrittenSpan => _inner.WrittenSpan;
        public int Capacity => _inner.Capacity;
        public void Clear() => _inner.Clear();
        public void Advance(int count) => _inner.Advance(count);
        public Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);
        public Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);
    }

    private sealed class ProbeWriter(bool pending) : PipeWriter, IValueTaskSource<FlushResult>, IThreadPoolWorkItem
    {
        private readonly byte[] _buffer = new byte[4096];
        private ManualResetValueTaskSourceCore<FlushResult> _source;
        private long _flushes, _registrations, _consumptions, _completionCallbacks;
        private int _activePublishers, _outstandingSources;

        internal long Flushes => Interlocked.Read(ref _flushes);
        internal long Registrations => Interlocked.Read(ref _registrations);
        internal long Consumptions => Interlocked.Read(ref _consumptions);
        internal long CompletionCallbacks => Interlocked.Read(ref _completionCallbacks);
        internal int ActivePublishers => Volatile.Read(ref _activePublishers);
        internal int OutstandingSources => Volatile.Read(ref _outstandingSources);
        public override void Advance(int bytes) { }
        public override Memory<byte> GetMemory(int sizeHint = 0) => _buffer;
        public override Span<byte> GetSpan(int sizeHint = 0) => _buffer;
        public override void CancelPendingFlush() { }
        public override void Complete(Exception? exception = null) { }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(Thread.CurrentThread.IsThreadPoolThread,
                "The fixture expects the send pump to execute on the only thread-pool worker.");
            Interlocked.Increment(ref _flushes);
            if (!pending)
                return new(new FlushResult(isCanceled: false, isCompleted: false));
            Require(Interlocked.Exchange(ref _outstandingSources, 1) == 0,
                "A new flush reused the transport source before consumption.");
            _source.Reset();
            return new(this, _source.Version);
        }

        public FlushResult GetResult(short token)
        {
            var result = _source.GetResult(token);
            Interlocked.Increment(ref _consumptions);
            Volatile.Write(ref _outstandingSources, 0);
            return result;
        }

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _source.OnCompleted(continuation, state, token, flags);
            Interlocked.Increment(ref _registrations);
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        void IThreadPoolWorkItem.Execute()
        {
            Interlocked.Increment(ref _activePublishers);
            try
            {
                _source.SetResult(new FlushResult(isCanceled: false, isCompleted: false));
                Interlocked.Increment(ref _completionCallbacks);
            }
            finally
            {
                Interlocked.Decrement(ref _activePublishers);
            }
        }
    }

    private sealed class DrainBarrier(RpcSession session, ProbeWriter output) : IThreadPoolWorkItem, IDisposable
    {
        private readonly AutoResetEvent _idle = new(false);
        private Exception? _failure;
        private long _executions;
        internal long Executions => Interlocked.Read(ref _executions);

        internal void WaitForPhysicalIdle()
        {
            _failure = null;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            if (!_idle.WaitOne(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("The send-pump fixture did not reach physical idle.");
            if (_failure is { } failure)
                throw failure;
        }

        void IThreadPoolWorkItem.Execute()
        {
            Interlocked.Increment(ref _executions);
            if (!session.IsConnected)
            {
                _failure = session.PublishedFailure ?? new InvalidOperationException("The fixture session closed.");
                _idle.Set();
            }
            else if (session.HasPendingSendPumpIdleWait && session.QueuedSendBytes == 0 &&
                     output.ActivePublishers == 0 && output.OutstandingSources == 0)
            {
                _idle.Set();
            }
            else
            {
                // Yield the sole worker to the already queued completion/continuation;
                // this is a reusable scheduling barrier, never a blocking worker wait.
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            }
        }

        public void Dispose() => _idle.Dispose();
    }

    private sealed class ProbeTransport(PipeReader input, PipeWriter output) : ITransportConnection
    {
        public string Id => "send-pump-paired-evidence";
        public PipeReader Input => input;
        public PipeWriter Output => output;
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;

        public async ValueTask DisposeAsync()
        {
            await Output.CompleteAsync().ConfigureAwait(false);
            await Input.CompleteAsync().ConfigureAwait(false);
        }
    }
}
