using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class ServerConnectionState
{
    // Set once after negotiation, before entering the request loop.
    internal bool DispatchPeerCalls { get; set; }
}

internal sealed partial class SharpLinkServer
{
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask InvokePeerServiceAsync(
        RpcGeneratedMethodExecutor execute,
        ServiceRegistration registration,
        ServerConnectionState connection,
        ServerDispatchPermit requestOwner,
        long requestId,
        ReadOnlySequence<byte> arguments,
        bool ownsDecodedPayload,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot? context,
        InvocationMethod method,
        RpcGeneratedEntryDeadline entry)
    {
        // The input PipeReader can advance as soon as this method suspends.
        // Copy only the borrowed arguments, under the existing decoded byte budget.
        // A compressed request already has a call-owned, budgeted buffer.
        var length = ownsDecodedPayload ? 0 : arguments.Length;
        var budget = length == 0 ? null : ResourceGovernor;
        if (budget is not null && !budget.TryReserveDecodedBytes(length))
            throw CreateDecodeResourceExhaustion(SharpLinkResourceExhaustion.ServerDecodedBytes,
                "Peer call argument byte budget is exhausted.");

        IRpcByteBufferWriter? owner = null;
        try
        {
            if (length != 0)
            {
                owner = CopyAdmissionPayload(arguments);
                arguments = new ReadOnlySequence<byte>(owner.WrittenMemory);
            }
            else if (!ownsDecodedPayload)
                arguments = default;

            // Upload frames may already follow the request in this read. OneWay
            // has its own retained input owner installed by the dispatch path.
            var descriptor = method.Descriptor;
            var oneWayInput = descriptor.Kind == RpcMethodKind.OneWay && descriptor.HasClientStreams;
            if (descriptor.HasClientStreams && !oneWayInput)
                ReservePreInvocationRequestStreams(connection, descriptor.ClientStreamCount, requestId, cancellationToken);

            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            cancellationToken.ThrowIfCancellationRequested();
            connection.GeneratedBridge.EnsureUserCodeEntry(requestId, context);
            entry.ThrowIfExpired();
            if (entry.Authentication?.IsExpired() == true)
                throw CreateExpiredAuthenticationError();

            // Keep one worker per admitted call. The dispatch owner awaits this
            // invocation (including any scope disposal) before releasing its permit.
            if (!oneWayInput && registration.TryGetStaticSingleton(connection.GeneratedBridge, requestId, out var singleton, context))
                await InvokeServiceTrackedAsync(execute, singleton, connection.Session, connection.GeneratedBridge,
                    requestId, arguments, output, cancellationToken, context, method, out _, out _,
                    entryDeadline: entry).ConfigureAwait(false);
            else
                await InvokeOwnedServiceAsync(execute, registration, connection, in requestOwner, requestId,
                    arguments, output, cancellationToken, context, method, oneWayInput, deferredInputs: true,
                    out _).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (owner is not null)
                    _runtimeContext.Buffers.Return(owner);
            }
            finally { budget?.ReleaseDecodedBytes(length); }
        }
    }
}
