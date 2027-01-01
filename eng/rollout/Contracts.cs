using SharpLink.Abstractions;
using SharpLink.Sdk;

[RpcContract]
public interface IJournal : IService
{
    ValueTask<string> RecordAsync(int id, CancellationToken token, SharpLinkCallContextValue context = default);
}

public static class ContractBuild
{
    public static string Group => "__GROUP__";
}
