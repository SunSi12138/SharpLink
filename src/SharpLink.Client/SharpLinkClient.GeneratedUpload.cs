namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private async Task RunGeneratedClientStreamsAsync<TStreams>(
        ClientConnection connection,
        TStreams streams,
        long requestId,
        PendingInputProducer admission,
        SharpLinkDynamicModuleLease producerLease,
        bool poolPendingSizedCredit)
        where TStreams : struct, IRpcClientStreamWriter
    {
        try
        {
            // The caller must get its result handle without running the synchronously
            // executing prefix of the application's input iterator.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (connection.PendingCalls.TryStartNStudyProducer(requestId, admission, poolPendingSizedCredit))
                await streams.WriteAsync(connection, requestId, admission.Token).ConfigureAwait(false);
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
