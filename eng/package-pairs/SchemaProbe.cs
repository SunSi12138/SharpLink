using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.ProtocolV2CrossVersion;

public enum AbiState { Pending = 17, Complete = 42 }

[RpcContract, SharpLinkDiscoverable]
public interface IAbiStates : IService
{
    [NonCancellable]
    ValueTask<AbiState> AdvanceAsync(AbiState state);
}

[RpcService]
public sealed class AbiStates : IAbiStates
{
    internal static int Calls;

    public ValueTask<AbiState> AdvanceAsync(AbiState state)
    {
        Interlocked.Increment(ref Calls);
        return ValueTask.FromResult(state == AbiState.Pending ? AbiState.Complete : AbiState.Pending);
    }
}

// Compile the typed call with the plug-in's SDK. The host has no reference to this contract.
public static class SchemaProbe
{
#if SHARPLINK_5
    public static async Task<int> InvokeAsync(PeerSession client)
#else
    public static async Task<int> InvokeAsync(ISharpLinkClient client)
#endif
    {
        var result = await client.GetProxy<IAbiStates>().AdvanceAsync(AbiState.Pending);
        if (Volatile.Read(ref AbiStates.Calls) != 1)
            throw new InvalidOperationException("Expected exactly one generated service dispatch.");
        return (int)result;
    }
}
