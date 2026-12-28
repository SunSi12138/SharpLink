using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IRpcTcpMixed : IService
{
    [NonCancellable]
    ValueTask<long> EchoAsync(long key, SharpLinkCallContextValue context = default);

    [NonCancellable]
    IAsyncEnumerable<long> DownloadAsync(long key, SharpLinkCallContextValue context = default);
}

[RpcService]
public sealed class RpcTcpMixedService : IRpcTcpMixed
{
    internal const int StreamLength = 16;
    private readonly Dictionary<string, Counts> _sessions = new(StringComparer.Ordinal);

    // Populated before the first RPC. Readers only mutate the per-connection counters.
    internal void Register(string id) => _sessions.Add(id, new());

    internal sealed class Counts
    {
        internal long Unary;
        internal long Streams;
    }

    internal Counts ForSession(string id) => _sessions[id];

    public ValueTask<long> EchoAsync(long key, SharpLinkCallContextValue context = default)
    {
        Interlocked.Increment(ref _sessions[context.SessionId!].Unary);
        return new(key);
    }

    public async IAsyncEnumerable<long> DownloadAsync(long key, SharpLinkCallContextValue context = default)
    {
        var counts = _sessions[context.SessionId!];
        for (var index = 0; index < StreamLength; index++)
            yield return key * StreamLength + index;
        Interlocked.Increment(ref counts.Streams);
        await Task.CompletedTask;
    }
}
