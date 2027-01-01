using System.Collections.Concurrent;
using SharpLink.Abstractions;
using SharpLink.Sdk;

[RpcService]
public sealed class Journal : IJournal
{
    public ConcurrentQueue<string> Entries { get; } = new();

    public ValueTask<string> RecordAsync(int id, CancellationToken token, SharpLinkCallContextValue context = default)
    {
        // Neither the tenant nor the session comes from the request body.
        var peer = context.Authentication;
        string entry = $"__GROUP__/{id}/{peer?.Subject}/{peer?.TenantId}/{context.SessionId}";
        Entries.Enqueue(entry);
        return ValueTask.FromResult(entry);
    }
}
