namespace SharpLink.Abstractions.Generated;

/// <summary>Provides the prepared execution entries of one generated server contract.</summary>
public interface IRpcStub
{
    /// <summary>Resolves the exact method facts and execution body during registration.</summary>
    /// <remarks>For a known method, return the manifest's full invocation descriptor, including its contract ID.
    /// For an unknown method, set <paramref name="method"/> to its default value and return false.</remarks>
    bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method);
}
