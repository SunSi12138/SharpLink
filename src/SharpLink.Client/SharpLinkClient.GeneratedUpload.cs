namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private static int GetPooledSizedCreditInputCount(ClientConnection connection,
        RpcMethodDescriptor method, in ResolvedCallControl control)
        => control.InputLifetime is null && connection.Session.IsPlainTcp &&
            connection.Session.CompressionProfile is null ? method.ClientStreamCount : 0;

    private async Task RunGeneratedClientStreamsAsync<TStreams>(
        ClientConnection connection,
        TStreams streams,
        long requestId,
        PendingInputProducer admission,
        SharpLinkDynamicModuleLease producerLease,
        int pooledSizedCreditInputCount)
        where TStreams : struct, IRpcClientStreamWriter
    {
        try
        {
            // The caller must get its result handle without running the synchronously
            // executing prefix of the application's input iterator.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (connection.PendingCalls.TryStartNStudyProducer(requestId, admission, pooledSizedCreditInputCount))
                await streams.WriteAsync(connection, requestId, admission.ProducerToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            connection.PendingCalls.TryComplete(requestId, PendingCallCompletionReason.SendFailure, exception);
        }
        finally
        {
            try { producerLease.Dispose(); }
            finally { connection.PendingCalls.ReleaseNStudyProducer(admission); }
        }
    }
}
