using System;
using System.Buffers;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

[MemoryDiagnoser(displayGenColumns: false)]
public class GeneratedMixedDtoListBenchmarks
{
    private SharpLinkRuntimeContext _context = null!;
    private IRpcCodec<List<GeneratedMixedDirectDto>> _codec = null!;
    private PooledByteBufferWriter _writer = null!;
    private List<GeneratedMixedDirectDto> _values = null!;

    // Each pair occupies 128 bytes, including item framing. Only the list count is extra.
    [Params(128, 1024, 4096, 16384)]
    public int Count { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _context = new SharpLinkRuntimeContextBuilder().Build();
        _codec = _context.Codecs.GetCodec<List<GeneratedMixedDirectDto>>();
        _writer = new PooledByteBufferWriter();
        _values = new(Count);
        for (var i = 0; i < Count; i++)
        {
            _values.Add(new GeneratedMixedDirectDto
            {
                Text1 = "汉🙂",
                Text2 = i % 2 == 0 ? "" : "x",
                Number = i,
                Optional = i % 2 == 0 ? null : -i,
                Flag = i % 3 == 0,
                Ratio = i * 0.5,
                Id = new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10)
            });
        }

        var written = Serialize();
        var decoded = _codec.Deserialize(new ReadOnlySequence<byte>(_writer.WrittenMemory));
        if (written != Count * 64 + (Count == 16384 ? 3 : 2) || decoded is null || decoded.Count != Count)
            throw new InvalidOperationException("Unexpected generated DTO list size.");
        for (var i = 0; i < Count; i++)
        {
            var x = _values[i];
            var y = decoded[i];
            if (x.Text1 != y.Text1 || x.Text2 != y.Text2 || x.Text3 != y.Text3 ||
                x.Number != y.Number || x.Optional != y.Optional || x.Flag != y.Flag ||
                x.Ratio != y.Ratio || x.Id != y.Id)
                throw new InvalidOperationException($"Generated DTO mismatch at index {i}.");
        }
    }

    [Benchmark]
    public int Serialize()
    {
        _writer.Clear();
        _codec.Serialize(_values, _writer);
        return _writer.WrittenCount;
    }

    [Benchmark]
    public List<GeneratedMixedDirectDto>? Deserialize()
        => _codec.Deserialize(new ReadOnlySequence<byte>(_writer.WrittenMemory));

    [GlobalCleanup]
    public void Cleanup()
    {
        _writer.Dispose();
        _context.Dispose();
    }
}

[RpcSerializable]
public sealed class GeneratedMixedListDto
{
    [RpcMember(1)] public List<GeneratedMixedDirectDto> Values { get; set; } = [];
}
