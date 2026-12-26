namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private static int GetPooledSizedCreditInputCount(ClientConnection connection,
        RpcMethodDescriptor method, in ResolvedCallControl control)
        => control.InputLifetime is null && connection.Session.IsPlainTcp &&
            connection.Session.CompressionProfile is null ? method.ClientStreamCount : 0;

    private void StartGeneratedClientStreams<TStreams>(
        ClientConnection connection,
        in TStreams streams,
        long requestId,
        PendingInputProducer admission,
        SharpLinkDynamicModuleLease producerLease,
        int pooledSizedCreditInputCount)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var runner = GeneratedClientStreamProducer<TStreams>.Rent();
        var tracked = false;
        try
        {
            BeginFrameworkOperation(runner, "ClientStreamingProducer");
            tracked = true;
            runner.Start(
                this,
                connection,
                in streams,
                requestId,
                admission,
                producerLease,
                pooledSizedCreditInputCount,
                ExecutionContext.Capture());
        }
        catch
        {
            if (tracked)
                CompleteFrameworkOperation(runner);
            throw;
        }
    }

    private sealed class GeneratedClientStreamProducer<TStreams> : IThreadPoolWorkItem
        where TStreams : struct, IRpcClientStreamWriter
    {
        private const int PoolSize = 16;
        private static readonly bool Poolable = !typeof(TStreams).IsCollectible;
        private static readonly GeneratedClientStreamProducer<TStreams>?[]? Pool =
            Poolable ? new GeneratedClientStreamProducer<TStreams>?[PoolSize] : null;
        private static readonly ContextCallback RunUnderContext = static state =>
            ((GeneratedClientStreamProducer<TStreams>)state!).RunCore();

        private readonly Action _onWriteCompleted;
        private SharpLinkClient? _client;
        private ClientConnection? _connection;
        private TStreams _streams;
        private long _requestId;
        private PendingInputProducer? _admission;
        private SharpLinkDynamicModuleLease _producerLease;
        private int _pooledSizedCreditInputCount;
        private ExecutionContext? _context;
        private ValueTask _writeTask;

        private GeneratedClientStreamProducer() => _onWriteCompleted = OnWriteCompleted;

        internal static GeneratedClientStreamProducer<TStreams> Rent()
        {
            if (Pool is { } pool)
            {
                int first = Environment.CurrentManagedThreadId;
                for (var i = 0; i < pool.Length; i++)
                {
                    ref var slot = ref pool[(first + i) & (PoolSize - 1)];
                    if (Volatile.Read(ref slot) is not null &&
                        Interlocked.Exchange(ref slot, null) is { } cached)
                        return cached;
                }
            }
            return new GeneratedClientStreamProducer<TStreams>();
        }

        internal void Start(
            SharpLinkClient client,
            ClientConnection connection,
            in TStreams streams,
            long requestId,
            PendingInputProducer admission,
            SharpLinkDynamicModuleLease producerLease,
            int pooledSizedCreditInputCount,
            ExecutionContext? context)
        {
            _client = client;
            _connection = connection;
            _streams = streams;
            _requestId = requestId;
            _admission = admission;
            _producerLease = producerLease;
            _pooledSizedCreditInputCount = pooledSizedCreditInputCount;
            _context = context;
            // The caller must get its result handle without running the synchronously
            // executing prefix of the application's input iterator.
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
        }

        void IThreadPoolWorkItem.Execute()
        {
            var context = _context;
            _context = null;
            if (context is null)
                RunCore();
            else
                ExecutionContext.Run(context, RunUnderContext, this);
        }

        private void RunCore()
        {
            var connection = _connection!;
            var admission = _admission!;
            try
            {
                if (!connection.PendingCalls.TryStartInputProducer(
                        _requestId, admission, _pooledSizedCreditInputCount))
                {
                    Finish();
                    return;
                }

                var write = _streams.WriteAsync(connection, _requestId, admission.ProducerToken);
                if (write.IsCompleted)
                {
                    write.GetAwaiter().GetResult();
                    Finish();
                    return;
                }

                _writeTask = write;
                write.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_onWriteCompleted);
            }
            catch (Exception exception)
            {
                HandleFailure(exception);
            }
        }

        private void OnWriteCompleted()
        {
            var write = _writeTask;
            _writeTask = default;
            try
            {
                write.GetAwaiter().GetResult();
                Finish();
            }
            catch (Exception exception)
            {
                HandleFailure(exception);
            }
        }

        private void HandleFailure(Exception exception)
        {
            Exception? unexpected = null;
            try
            {
                _connection!.PendingCalls.TryComplete(
                    _requestId, PendingCallCompletionReason.SendFailure, exception);
            }
            catch (Exception completionFault)
            {
                unexpected = completionFault;
            }
            finally
            {
                Finish(unexpected);
            }
        }

        private void Finish(Exception? supervisorFault = null)
        {
            var client = _client!;
            var connection = _connection!;
            var admission = _admission!;
            var lease = _producerLease;
            _client = null;
            _connection = null;
            _streams = default;
            _requestId = 0;
            _admission = null;
            _producerLease = default;
            _pooledSizedCreditInputCount = 0;
            _context = null;
            _writeTask = default;

            var clean = supervisorFault is null;
            try
            {
                try { lease.Dispose(); }
                finally { connection.PendingCalls.ReleaseInputProducer(admission); }
            }
            catch (Exception cleanupFault)
            {
                clean = false;
                supervisorFault = supervisorFault is null
                    ? cleanupFault
                    : new AggregateException(supervisorFault, cleanupFault);
            }
            finally
            {
                client.CompleteFrameworkOperation(this, supervisorFault);
            }

            if (!clean || Pool is not { } pool)
                return;

            int first = Environment.CurrentManagedThreadId;
            for (var i = 0; i < pool.Length; i++)
            {
                ref var slot = ref pool[(first + i) & (PoolSize - 1)];
                if (Volatile.Read(ref slot) is null &&
                    Interlocked.CompareExchange(ref slot, this, null) is null)
                    return;
            }
        }
    }
}
