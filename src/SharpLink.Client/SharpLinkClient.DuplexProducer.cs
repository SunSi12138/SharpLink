namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private sealed class DuplexStreamProducerRunner<TResponse, TStreams> : IThreadPoolWorkItem
        where TStreams : struct, IRpcClientStreamWriter
    {
        private const int PoolSize = 16;
        private static readonly bool Poolable = !typeof(TResponse).IsCollectible && !typeof(TStreams).IsCollectible;
        private static readonly DuplexStreamProducerRunner<TResponse, TStreams>?[]? Pool =
            Poolable ? new DuplexStreamProducerRunner<TResponse, TStreams>?[PoolSize] : null;
        private static readonly ContextCallback RunUnderContext = static state =>
            ((DuplexStreamProducerRunner<TResponse, TStreams>)state!).RunProducerCore();

        private readonly Action _onEmissionCompleted;
        private readonly Action _onWriteCompleted;
        private SharpLinkClient? _client;
        private PooledAsyncStreamDispatcher<TResponse>? _dispatcher;
        private long _registrationLease;
        private ClientConnection? _connection;
        private long _requestId;
        private PendingInputProducer? _admission;
        private SharpLinkDynamicModuleLease _producerLease;
        private TStreams _streams;
        private ValueTask _pending;
        private int _pooledSizedCreditInputCount;
        private ExecutionContext? _context;

        private DuplexStreamProducerRunner()
        {
            _onEmissionCompleted = OnEmissionCompleted;
            _onWriteCompleted = OnWriteCompleted;
        }

        internal static DuplexStreamProducerRunner<TResponse, TStreams> Rent()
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
            return new DuplexStreamProducerRunner<TResponse, TStreams>();
        }

        internal void Start(
            SharpLinkClient client,
            PooledAsyncStreamDispatcher<TResponse> dispatcher,
            long registrationLease,
            ClientConnection connection,
            long requestId,
            PendingInputProducer admission,
            SharpLinkDynamicModuleLease producerLease,
            in TStreams streams,
            ValueTask emission,
            int pooledSizedCreditInputCount,
            ExecutionContext? context)
        {
            _client = client;
            _dispatcher = dispatcher;
            _registrationLease = registrationLease;
            _connection = connection;
            _requestId = requestId;
            _admission = admission;
            _producerLease = producerLease;
            _streams = streams;
            _pooledSizedCreditInputCount = pooledSizedCreditInputCount;
            _context = context;

            if (emission.IsCompleted)
            {
                try
                {
                    emission.GetAwaiter().GetResult();
                    // A duplex handler may respond before reading any input. Keep that
                    // output observable even when the producer has a synchronous prefix.
                    ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
                }
                catch (Exception exception)
                {
                    HandleFailure(exception);
                }
                return;
            }

            _pending = emission;
            try
            {
                emission.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_onEmissionCompleted);
            }
            catch (Exception exception)
            {
                _pending = default;
                HandleFailure(exception);
            }
        }

        private void OnEmissionCompleted()
        {
            var emission = _pending;
            _pending = default;
            try
            {
                emission.GetAwaiter().GetResult();
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
            }
            catch (Exception exception)
            {
                HandleFailure(exception);
            }
        }

        void IThreadPoolWorkItem.Execute()
        {
            var context = _context;
            _context = null;
            if (context is null)
                RunProducerCore();
            else
                ExecutionContext.Run(context, RunUnderContext, this);
        }

        private void RunProducerCore()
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

                _pending = write;
                write.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_onWriteCompleted);
            }
            catch (Exception exception)
            {
                HandleFailure(exception);
            }
        }

        private void OnWriteCompleted()
        {
            var write = _pending;
            _pending = default;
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
                _client!.CompleteFailedGeneratedStream(
                    _dispatcher!, _connection, _requestId, exception);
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
            var dispatcher = _dispatcher!;
            var registrationLease = _registrationLease;
            var connection = _connection;
            var admission = _admission;
            var lease = _producerLease;

            _client = null;
            _dispatcher = null;
            _registrationLease = 0;
            _connection = null;
            _requestId = 0;
            _admission = null;
            _producerLease = default;
            _streams = default;
            _pending = default;
            _pooledSizedCreditInputCount = 0;
            _context = null;

            var clean = supervisorFault is null;
            try
            {
                ReleaseDuplexProducer(dispatcher, registrationLease, connection, admission, lease);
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
