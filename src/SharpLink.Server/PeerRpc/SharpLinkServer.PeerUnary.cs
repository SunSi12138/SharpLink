using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask InvokeReverseUnaryAsync(
        RpcGeneratedMethodExecutor execute,
        object service,
        ServerConnectionState connection,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot? context,
        InvocationMethod method,
        RpcGeneratedEntryDeadline entry)
    {
        // The input PipeReader can advance as soon as this method suspends.
        // Copy only the borrowed arguments, under the existing decoded byte budget.
        var length = arguments.Length;
        var budget = length == 0 ? null : ResourceGovernor;
        if (budget is not null && !budget.TryReserveDecodedBytes(length))
            throw CreateDecodeResourceExhaustion(SharpLinkResourceExhaustion.ServerDecodedBytes,
                "Reverse unary argument byte budget is exhausted.");

        IRpcByteBufferWriter? owner = null;
        try
        {
            if (length != 0)
                owner = CopyAdmissionPayload(arguments);
            arguments = owner is null ? default : new ReadOnlySequence<byte>(owner.WrittenMemory);

            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            cancellationToken.ThrowIfCancellationRequested();
            connection.GeneratedBridge.EnsureUserCodeEntry(requestId, context);
            entry.ThrowIfExpired();
            // Use the captured executor and chain. The original response owner
            // observes the returned ValueTask and owns the reply and call permit.
            await InvokeServiceTrackedAsync(execute, service, connection.Session, connection.GeneratedBridge,
                requestId, arguments, output, cancellationToken, context, method, out _, out _,
                entryDeadline: entry).ConfigureAwait(false);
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
