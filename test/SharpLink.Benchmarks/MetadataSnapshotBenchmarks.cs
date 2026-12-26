using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, launchCount: 1, warmupCount: 3, iterationCount: 10)]
public class MetadataSnapshotBenchmarks
{
    private readonly ReadOnlySequence<byte>[] _requests = new ReadOnlySequence<byte>[256];
    private SharpLinkRuntimeContext _context = null!;
    private RpcSession _session = null!;
    private ProtocolV2FrameFlags _flags;
    private SharpLinkMetadata? _snapshot;
    private int _request;

    // -1 omits the metadata flag. Zero sends an explicit empty collection.
    [Params(-1, 0, 1, 2, 8)]
    public int EntryCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _context = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        _session = new RpcSession(new BenchmarkTransport("metadata"),
            new RpcSessionCreationOptions(RpcSessionRole.Server, _context));
        if (!_session.TryCompleteHandshake(new NegotiatedSessionOptions(
                ProtocolV2Constants.MinorVersion, ProtocolV2Capabilities.Metadata,
                _context.Protocol.MaxFramePayloadBytes, _context.FlowControl.StreamReceiveWindowBytes,
                _context.FlowControl.ConnectionReceiveWindowBytes)))
            throw new InvalidOperationException("Metadata session handshake failed.");

        _flags = EntryCount < 0 ? ProtocolV2FrameFlags.None : ProtocolV2FrameFlags.HasMetadata;
        for (var request = 0; request < _requests.Length; request++)
        {
            var writer = new ArrayBufferWriter<byte>();
            writer.Write(new byte[ProtocolV2Constants.RequestPrefixBytes]);
            if (EntryCount >= 0)
            {
                var entries = new KeyValuePair<string, string>[EntryCount];
                for (var index = 0; index < entries.Length; index++)
                    entries[index] = new($"key{index}", $"value{request:x2}");
                var metadata = new SharpLinkMetadata(entries);
                var length = ProtocolV2PayloadCodec.GetMetadataPayloadLength(metadata);
                ProtocolV2PayloadCodec.WriteVarUInt32(writer, checked((uint)length));
                ProtocolV2PayloadCodec.WriteMetadata(writer, metadata);
            }
            _requests[request] = new ReadOnlySequence<byte>(writer.WrittenMemory);
        }
        _snapshot = DecodeEnvelope();
        if ((_snapshot?.Count ?? -1) != EntryCount)
            throw new InvalidOperationException("Unexpected metadata count.");
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _session.DisposeAsync().ConfigureAwait(false);
        _context.Dispose();
    }

    // Rotate equal-length prebuilt requests to change values without measuring input construction.
    [Benchmark]
    public SharpLinkMetadata? DecodeEnvelope()
        => ServerRequestEnvelopeReader.Read(_session, _requests[_request++ & (_requests.Length - 1)],
            _flags, _context.Protocol.MaxMetadataBytes, TimeProvider.System).Metadata;

    [Benchmark]
    public int ReadByIndex()
    {
        var snapshot = _snapshot;
        if (snapshot is null)
            return 0;
        var length = 0;
        for (var index = 0; index < snapshot.Count; index++)
            length += snapshot[index].Value.Length;
        return length;
    }

    [Benchmark]
    public int Enumerate()
    {
        var snapshot = _snapshot;
        if (snapshot is null)
            return 0;
        var length = 0;
        foreach (var entry in snapshot)
            length += entry.Value.Length;
        return length;
    }
}
