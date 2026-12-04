// Diagnostic-only experiment: actual StreamPipeReader, controlled pending stream and retained buffer.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

internal static class C03ReadStartCalibration
{
    private const int Repeats = 64;
    private const int Batch = 16;
    private static readonly Action<object?> s_noop = static _ => { };

    private sealed record BoxRow(int Round, int Index, long Bytes, string SourceType,
        bool FirstObservation, bool Pending);
    private sealed record NodeRow(int Iteration, string Scenario, long Bytes, bool SameBox,
        bool Pending, C03NodeWitness Node);

    internal static void Run(string output)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var boxes = new List<BoxRow>(Repeats * Batch);
        var sequential = new List<BoxRow>(Repeats);
        var nodes = new List<NodeRow>(Repeats * 2);
        string? error = null;
        try
        {
            if (Environment.Version.Major != 10 || Environment.ProcessorCount > Batch - 2)
                throw new InvalidOperationException("Expected .NET 10 and bounded CPU count for forced cache exhaustion.");

            // Everything runs on one synchronous coordinator. No concurrent consumers,
            // no GC forcing, no mutation of runtime cache fields.
            CalibrateBoxes(boxes, sequential);
            CalibrateNodes(nodes, inner: false);
            CalibrateNodes(nodes, inner: true);
        }
        catch (Exception e)
        {
            error = e.ToString();
        }

        var expectedBoxType = boxes.Where(r => r.Bytes == 216 && r.FirstObservation && r.Pending)
            .Select(r => r.SourceType).Distinct().ToArray();
        var boxSignature = expectedBoxType.Length == 1 &&
            expectedBoxType[0].Contains("StateMachineBox", StringComparison.Ordinal) &&
            expectedBoxType[0].Contains("StreamPipeReader", StringComparison.Ordinal) &&
            boxes.Count == Repeats * Batch &&
            Enumerable.Range(0, Repeats).All(round => boxes.Any(r => r.Round == round &&
                r.Bytes == 216 && r.FirstObservation && r.Pending)) &&
            boxes.All(r => r.Pending && (r.Bytes == 0 || (r.Bytes == 216 &&
                r.FirstObservation && r.SourceType == expectedBoxType[0]))) &&
            sequential.Count == Repeats && sequential.All(r => r.Pending && r.Bytes == 0 && !r.FirstObservation);

        bool NodeSignature(string scenario) => nodes.Count(r => r.Scenario == scenario) == Repeats &&
            nodes.Where(r => r.Scenario == scenario).All(r =>
                r.Bytes == 80 && r.SameBox && r.Pending && r.Node.SameSource &&
                r.Node.SameRegistrations && r.Node.FreeListWasEmpty &&
                r.Node.ActiveHeadChanged && !r.Node.ActiveHeadWasPriorFreeHead &&
                r.Node.HeadNextWasPriorHead &&
                r.Node.ActiveHeadType == "System.Threading.CancellationTokenSource+CallbackNode" &&
                (scenario == "external" ? r.Node.CallbackStateIsReader : !r.Node.CallbackStateIsReader));

        var external = NodeSignature("external");
        var inner = NodeSignature("internal");
        var result = new
        {
            Status = error is not null ? "INCONCLUSIVE_ERROR" :
                boxSignature && external && inner ? "CALIBRATED_SIGNATURES" : "INCONCLUSIVE_SIGNATURE",
            Error = error,
            Framework = RuntimeInformation.FrameworkDescription,
            RuntimePatch = Environment.Version.ToString(),
            LogicalProcessors = Environment.ProcessorCount,
            PipelinesAssembly = typeof(PipeReader).Assembly.FullName,
            PipelinesInformationalVersion = System.Reflection.CustomAttributeExtensions
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(PipeReader).Assembly)?
                .InformationalVersion,
            BoxSignature = boxSignature,
            ExternalCallbackSignature = external,
            InternalCallbackSignature = inner,
            ExpectedBoxType = expectedBoxType,
            BoxRows = boxes,
            SequentialRows = sequential,
            NodeRows = nodes
        };
        File.WriteAllText(output, JsonSerializer.Serialize(result,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }) + "\n");
        Console.WriteLine($"ReadStart calibration: {result.Status}");
        if (error is not null)
            Console.Error.WriteLine(error);
        if (result.Status != "CALIBRATED_SIGNATURES")
            Environment.ExitCode = 2;
    }

    private static void CalibrateBoxes(List<BoxRow> boxes, List<BoxRow> sequential)
    {
        var readers = Enumerable.Range(0, Batch).Select(_ => new ReaderCase(false)).ToArray();
        var pending = new ValueTask<ReadResult>[Batch];
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        try
        {
            // Warm every segment and both schedules; keep identities of prior boxes.
            for (var round = -8; round < Repeats; round++)
            {
                for (var i = 0; i < readers.Length; i++)
                {
                    var reader = readers[i];
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    var read = reader.Reader.ReadAsync();
                    var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                    var source = C03ReadIdentity.ReadSource(read)
                        ?? throw new InvalidOperationException("Forced pending read has no backing source.");
                    var row = new BoxRow(round, i, bytes, source.GetType().FullName!,
                        seen.Add(source), !read.IsCompleted);
                    if (round >= 0)
                        boxes.Add(row);
                    pending[i] = read;
                }
                // Every read was started before the first lease was returned. This
                // exhausts the real one-per-thread / one-per-core box caches.
                for (var i = 0; i < readers.Length; i++)
                    readers[i].Finish(pending[i]);
            }

            for (var i = 0; i < Repeats; i++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var read = readers[0].Reader.ReadAsync();
                var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                var source = C03ReadIdentity.ReadSource(read)!;
                sequential.Add(new(i, 0, bytes, source.GetType().FullName!,
                    seen.Add(source), !read.IsCompleted));
                readers[0].Finish(read);
            }
        }
        finally
        {
            foreach (var reader in readers)
                reader.Dispose();
        }
    }

    private static void CalibrateNodes(List<NodeRow> rows, bool inner)
    {
        // External registration is performed by actual StreamPipeReader.Core.
        // Internal registration is performed by the controlled stream using its
        // received internal token, to isolate the same CTS node mechanism.
        // This second arm models a lower layer; it is not a socket-path proof.
        for (var i = -8; i < Repeats; i++)
        {
            using var reader = new ReaderCase(inner);
            using var external = new CancellationTokenSource();
            var token = inner ? default : external.Token;
            var warm = reader.Reader.ReadAsync(token);
            var cached = C03ReadIdentity.ReadSource(warm)
                ?? throw new InvalidOperationException("Warm read was not pending.");
            reader.Finish(warm);

            var cts = inner ? C03ReadIdentity.InternalSource(reader.Reader)! : external;
            // Occupy the previously returned callback node. No further free
            // nodes are allowed: if a different runtime caches more, fail closed.
            using var held = cts.Token.UnsafeRegister(s_noop, null);
            var beforeNodes = C03ReadIdentity.CaptureSource(cts);
            if (beforeNodes.Registrations is null || beforeNodes.FreeHead is not null ||
                beforeNodes.ActiveHead is null)
                throw new InvalidOperationException("Callback-node cache exhaustion was not established.");
            var before = GC.GetAllocatedBytesForCurrentThread();
            var read = reader.Reader.ReadAsync(token);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            var afterNodes = C03ReadIdentity.CaptureSource(cts);
            var witness = C03ReadIdentity.DescribeNodes(reader.Reader, beforeNodes, afterNodes);
            var row = new NodeRow(i, inner ? "internal" : "external", bytes,
                ReferenceEquals(cached, C03ReadIdentity.ReadSource(read)), !read.IsCompleted, witness);
            if (i >= 0)
                rows.Add(row);
            reader.Finish(read);
        }
    }

    private sealed class ReaderCase : IDisposable
    {
        private readonly FixedPool _pool = new();
        private readonly ControlledStream _stream;
        internal PipeReader Reader { get; }

        internal ReaderCase(bool register)
        {
            _stream = new(register);
            Reader = PipeReader.Create(_stream, new StreamPipeReaderOptions(
                pool: _pool, bufferSize: 16 * 1024, minimumReadSize: 1024, leaveOpen: true));
        }

        internal void Finish(ValueTask<ReadResult> read)
        {
            if (read.IsCompleted)
                throw new InvalidOperationException("Read did not stay pending until controlled publication.");
            _stream.Publish();
            if (!read.IsCompletedSuccessfully)
                throw new InvalidOperationException("Expected inline completion on the coordinator.");
            var result = read.GetAwaiter().GetResult();
            if (result.IsCanceled || result.IsCompleted || result.Buffer.Length != 1 ||
                result.Buffer.FirstSpan[0] != 0x5a)
                throw new InvalidOperationException("Unexpected controlled read result.");
            Reader.AdvanceTo(result.Buffer.End);
        }

        public void Dispose()
        {
            Reader.Complete();
            _stream.Dispose();
            _pool.Dispose();
        }
    }

    private sealed class FixedPool : MemoryPool<byte>, IMemoryOwner<byte>
    {
        private readonly byte[] _bytes = new byte[16 * 1024];
        private bool _leased;
        public override int MaxBufferSize => _bytes.Length;
        public Memory<byte> Memory => _leased ? _bytes : throw new InvalidOperationException("Not rented.");
        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            if (_leased || minBufferSize > _bytes.Length)
                throw new InvalidOperationException("Unexpected buffer demand.");
            _leased = true;
            return this;
        }

        void IDisposable.Dispose()
        {
            if (!_leased)
                throw new InvalidOperationException("Double buffer return.");
            _leased = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (_leased)
                throw new InvalidOperationException("Buffer lease escaped.");
        }
    }

    private sealed class ControlledStream(bool register) : Stream, IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;
        private Memory<byte> _buffer;
        private CancellationTokenRegistration _registration;
        private bool _pending;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pending || buffer.IsEmpty || cancellationToken.IsCancellationRequested)
                throw new InvalidOperationException("Unexpected read.");
            _pending = true;
            _buffer = buffer;
            _core.Reset();
            if (register)
                _registration = cancellationToken.UnsafeRegister(s_noop, this);
            return new ValueTask<int>(this, _core.Version);
        }

        internal void Publish()
        {
            if (!_pending)
                throw new InvalidOperationException("No read to complete.");
            _buffer.Span[0] = 0x5a;
            _core.SetResult(1);
        }

        int IValueTaskSource<int>.GetResult(short token)
        {
            try { return _core.GetResult(token); }
            finally
            {
                _registration.Dispose();
                _registration = default;
                _buffer = default;
                _pending = false;
            }
        }

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
