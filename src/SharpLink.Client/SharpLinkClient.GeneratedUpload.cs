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
        // Uploads have no output dispatcher. Reuse the duplex producer's
        // ownership, scheduling and exception handling with an empty emission.
        var runner = GeneratedStreamProducer<object, TStreams>.Rent();
        var context = ExecutionContext.Capture();
        BeginFrameworkOperation(runner, "ClientStreamingProducer");
        try
        {
            runner.Start(this, null, 0, connection, requestId, admission, producerLease,
                in streams, default, pooledSizedCreditInputCount, context);
        }
        catch
        {
            CompleteFrameworkOperation(runner);
            throw;
        }
    }

    private sealed class GeneratedStreamProducer<TResponse, TStreams> : IThreadPoolWorkItem, IPeerInputProducerExit
        where TStreams : struct, IRpcClientStreamWriter
    {
        private const int PoolSize = 16;
        private static readonly bool Poolable = !typeof(TResponse).IsCollectible && !typeof(TStreams).IsCollectible;
        private static readonly GeneratedStreamProducer<TResponse, TStreams>?[]? Pool =
            Poolable ? new GeneratedStreamProducer<TResponse, TStreams>?[PoolSize] : null;
        private static readonly ContextCallback RunUnderContext = static state =>
            ((GeneratedStreamProducer<TResponse, TStreams>)state!).RunProducerCore();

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
        private Exception? _supervisorFault;

        private GeneratedStreamProducer()
        {
            _onEmissionCompleted = OnEmissionCompleted;
            _onWriteCompleted = OnWriteCompleted;
        }

        internal static GeneratedStreamProducer<TResponse, TStreams> Rent()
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
            return new GeneratedStreamProducer<TResponse, TStreams>();
        }

        internal void Start(
            SharpLinkClient client,
            PooledAsyncStreamDispatcher<TResponse>? dispatcher,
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

            try
            {
                if (emission.IsCompleted)
                {
                    emission.GetAwaiter().GetResult();
                    // A duplex handler may respond before reading any input. Keep that
                    // output observable even when the producer has a synchronous prefix.
                    ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
                    return;
                }

                _pending = emission;
                emission.ConfigureAwait(false).GetAwaiter().OnCompleted(_onEmissionCompleted);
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

                if (admission.Peer && _dispatcher is { } dispatcher)
                {
                    // The published route and pending ID now own response dispatch.
                    // This registration pin also blocks MoveNext from seeing EOF.
                    // Drop it before any application writer or token callback can
                    // wait for that EOF. A late writer fault must use its original
                    // request ID, never touch a potentially re-rented dispatcher.
                    var generation = _registrationLease;
                    _dispatcher = null;
                    _registrationLease = 0;
                    dispatcher.ReleaseRegistrationRetention(generation);
                }

                var write = _streams.WriteAsync(connection, _requestId, admission.ProducerToken);
                if (write.IsCompleted)
                {
                    write.GetAwaiter().GetResult();
                    Finish();
                    return;
                }

                _pending = write;
                // Preserve the writer's execution context when a source completes
                // inline on another request's thread.
                write.ConfigureAwait(false).GetAwaiter().OnCompleted(_onWriteCompleted);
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
                if (_dispatcher is { } dispatcher)
                    _client!.CompleteFailedGeneratedStream(dispatcher, _connection, _requestId, exception);
                else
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

        OutboundPendingTable IPeerInputProducerExit.Table => _connection!.PendingCalls;

        private void Finish(Exception? supervisorFault = null)
        {
            if (_admission is { Peer: true, Started: true } admission)
            {
                // The application may keep a token registration beyond iterator
                // disposal. Retain the module and supervisor, not the input itself.
                _streams = default;
                _supervisorFault = supervisorFault;
                if (admission.TryHandOff(this))
                    return;
            }
            FinishCore(supervisorFault);
        }

        void IPeerInputProducerExit.FinishAfterNotification() => FinishCore(_supervisorFault);

        private void FinishCore(Exception? supervisorFault)
        {
            var client = _client!;
            var dispatcher = _dispatcher;
            var registrationLease = _registrationLease;
            var connection = _connection;
            var admission = _admission;
            var lease = _producerLease;

            _supervisorFault = null;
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
                ReleaseGeneratedProducer(dispatcher, registrationLease, connection, admission, lease);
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
