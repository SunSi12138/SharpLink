using System.Net;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

internal static partial class Program
{
    private static SharpLinkClient CreateClient(string name, int port, Admission? admission)
    {
        var builder = SharpClientBuilder.Create().DisableRequestTimeout()
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseEndpoint(new SharpLinkEndpoint { Id = name, Address = new SharpLinkTcpAddress("127.0.0.1", port) },
                SharpLinkTransportFactories.Sockets());
        if (admission is not null)
            builder.UseEndpointAdmission(admission);
        return (SharpLinkClient)builder.Build();
    }

    private static Guid Session(SharpLinkClient client)
    {
        var session = client.GetVersionConnections().Single().ObservedSession?.PhysicalSessionId ?? Guid.Empty;
        Check(session != Guid.Empty, "no actual TCP session");
        return session;
    }

    private static void Check(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException(message);
    }

    private sealed class Admission(int capacity) : ISharpLinkEndpointAdmissionPolicy
    {
        private readonly int[] _reports = new int[capacity];
        internal int Acquired, Rejected, Succeeded, Invalid;
        internal bool Complete => Invalid == 0 && Acquired <= _reports.Length &&
            _reports.AsSpan(0, Acquired).IndexOf(0) < 0;

        public SharpLinkEndpointAdmissionDecision TryAcquire(in SharpLinkEndpointCandidate endpoint, in RpcMethodDescriptor method)
            => new(true, Interlocked.Increment(ref Acquired), null);

        public void Report(in SharpLinkEndpointOutcome outcome, long token)
        {
            if (token <= 0 || token > _reports.Length || Interlocked.Exchange(ref _reports[(int)token - 1], 1) != 0)
                Interlocked.Increment(ref Invalid);
            if (outcome is { Kind: SharpLinkEndpointOutcomeKind.RemoteError,
                    ErrorCode: SharpLinkErrorCode.ResourceExhausted, ResponseObserved: true } && token > 0)
                Interlocked.Increment(ref Rejected);
            else if (outcome is { Kind: SharpLinkEndpointOutcomeKind.Success, ResponseObserved: true })
                Interlocked.Increment(ref Succeeded);
            else
                Interlocked.Increment(ref Invalid);
        }
    }

}

[RpcContract]
public interface ICapacityProof : IService
{
    [NonCancellable] ValueTask<int> HoldAsync();
    [Idempotent, NonCancellable] ValueTask<int> TryAsync(int value);
    ValueTask<int> CancellableTryAsync(int value, CancellationToken cancellationToken);
    ValueTask<int> CancellableHoldAsync(CancellationToken cancellationToken);
}

[RpcService]
public sealed class CapacityProofService : ICapacityProof
{
    internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource CancelEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource CancelObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int HandlerEntries;

    public async ValueTask<int> HoldAsync()
    {
        Entered.TrySetResult();
        await Release.Task.ConfigureAwait(false);
        return 42;
    }

    public ValueTask<int> TryAsync(int value)
    {
        Interlocked.Increment(ref HandlerEntries);
        return new(value);
    }

    public ValueTask<int> CancellableTryAsync(int value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return TryAsync(value);
    }

    public async ValueTask<int> CancellableHoldAsync(CancellationToken cancellationToken)
    {
        CancelEntered.TrySetResult();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CancelObserved.TrySetResult();
            throw;
        }
        throw new InvalidOperationException("Expected the actual invocation token to cancel.");
    }
}
