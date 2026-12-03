namespace SharpLink.Generator;

public partial class RpcGenerator
{
    // Limit this path to already-interface-bound codecs. Concrete generated/custom codecs
    // keep their exact bound member and must not be erased to an interface on suspension.
    private static bool CanPoolUnaryStubResult(
        RpcMethodModel method,
        IReadOnlyDictionary<string, string> concreteCodecTypes)
        => method.ReturnsValueTask && !method.IsVoid && !method.IsOneWay && !method.IsStreamReturn &&
           !method.Parameters.Any(static parameter => parameter.IsStream) &&
           !concreteCodecTypes.ContainsKey(GetResponseCodecLookupType(method));

    private static void AppendPooledUnaryStubResult(StringBuilder sb)
    {
        // Keep the private owner per stub/closed TResult and the collectible guard.
        // Bounded, producer-home shards let a request thread rent the object returned
        // by a different completion thread; no shipping runtime/ABI dependency.
        sb.AppendLine("""
                private static class __UnaryResultPool<TResult>
                {
                    internal static readonly bool Enabled = !typeof(__UnaryResultPool<TResult>).IsCollectible;

                    internal static ValueTask WriteAsync(ValueTask<TResult> task, IRpcCodec<TResult> codec,
                        IBufferWriter<byte> output, bool responseNullable)
                    {
                        // Completed faults/cancellations and suppressed flow retain the
                        // established async behavior; the synchronous success path in
                        // the generated method never enters this helper.
                        if (task.IsCompleted || ExecutionContext.Capture() is not { } context)
                            return WriteFallbackAsync(task, codec, output, responseNullable);
                        return Owner.Start(task, codec, output, responseNullable, context);
                    }

                    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
                    private static async ValueTask WriteFallbackAsync(ValueTask<TResult> task, IRpcCodec<TResult> codec,
                        IBufferWriter<byte> output, bool responseNullable)
                    {
                        var result = await task.ConfigureAwait(false);
                        __ValidateResponse(result, responseNullable);
                        codec.Serialize(result!, output);
                    }

                    private sealed class Owner : global::System.Threading.Tasks.Sources.IValueTaskSource, IThreadPoolWorkItem
                    {
                        private const int Shards = 8;
                        private const int SlotsPerShard = 8;
                        private const int ProducerExited = 1;
                        private const int ConsumerExited = 2;
                        private static readonly Owner?[] Slots = new Owner?[Shards * SlotsPerShard];
                        private readonly WakeSignal _wake;
                        private bool _workerStarted;
                        private global::System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<bool> _completion;
                        private ValueTask<TResult> _task;
                        private IRpcCodec<TResult>? _codec;
                        private IBufferWriter<byte>? _output;
                        private ExecutionContext? _context;
                        private bool _responseNullable;
                        private int _home;
                        private int _lifetime;

                        private Owner() => _wake = new WakeSignal(this);

                        internal static ValueTask Start(ValueTask<TResult> task, IRpcCodec<TResult> codec,
                            IBufferWriter<byte> output, bool responseNullable, ExecutionContext context)
                        {
                            var home = (Environment.CurrentManagedThreadId & (Shards - 1)) * SlotsPerShard;
                            var owner = Rent(home);
                            owner._home = home;
                            owner._lifetime = 0;
                            owner._task = task;
                            owner._codec = codec;
                            owner._output = output;
                            owner._responseNullable = responseNullable;
                            owner._context = context;
                            var result = new ValueTask(owner, owner._completion.Version);
                            // Cold owners start exactly one persistent async worker on a
                            // clean ThreadPool context. Warm owners already have a parked
                            // compiler state machine. Wake it inline, using only public
                            // ValueTaskSource and ThreadPool APIs.
                            if (owner._workerStarted)
                                owner._wake.Wake();
                            else
                            {
                                owner._workerStarted = true;
                                ThreadPool.UnsafeQueueUserWorkItem(owner, preferLocal: false);
                            }
                            return result;
                        }

                        private static Owner Rent(int home)
                        {
                            for (var i = 0; i < Slots.Length; i++)
                            {
                                ref var slot = ref Slots[(home + i) & (Slots.Length - 1)];
                                if (Volatile.Read(ref slot) is not null &&
                                    Interlocked.Exchange(ref slot, null) is { } owner)
                                    return owner;
                            }
                            return new Owner();
                        }

                        void IThreadPoolWorkItem.Execute()
                        {
                            // This is an unflowed work item, not an application request.
                            // The parked worker only retains this clean neutral context.
                            _ = WorkAsync(ExecutionContext.Capture()!);
                        }

                        private async Task WorkAsync(ExecutionContext neutral)
                        {
                            while (true)
                            {
                                Exception? failure = null;
                                try
                                {
                                    ExecutionContext.Restore(_context!);
                                    _context = null;
                                    // The actual compiler awaiter enables the runtime's
                                    // state-machine-aware scheduling path. This frame is
                                    // created once per worker, not once per invocation.
                                    var result = await _task.ConfigureAwait(false);
                                    __ValidateResponse(result, _responseNullable);
                                    _codec!.Serialize(result!, _output!);
                                }
                                catch (Exception exception)
                                {
                                    failure = exception;
                                }
                                finally
                                {
                                    _context = null;
                                    _task = default;
                                    _codec = null;
                                    _output = null;
                                    _responseNullable = false;
                                }

                                try
                                {
                                    if (failure is null)
                                        _completion.SetResult(true);
                                    else
                                        _completion.SetException(failure);
                                }
                                finally
                                {
                                    failure = null;
                                    // Clear request context from the persistent builder
                                    // before parking. Its next await captures only neutral.
                                    ExecutionContext.Restore(neutral);
                                }

                                // Do not publish the owner from SetResult's finally.
                                // Only the next wake registration proves the worker can
                                // accept another invocation. The consumer must also exit.
                                await _wake.WaitAsync().ConfigureAwait(false);
                            }
                        }

                        private void OnWorkerParked()
                        {
                            if (Interlocked.Or(ref _lifetime, ProducerExited) == ConsumerExited)
                                Return();
                            // No owner access after publication.
                        }

                        // Private single-producer/single-consumer wake source. A rental is
                        // published only after registration, so Wake cannot precede it.
                        // Snapshot delegate/state before invoking: the worker may register
                        // its next wait inline before Wake returns. Do not use/reset a
                        // ManualResetValueTaskSourceCore inside its own inline callback.
                        private sealed class WakeSignal(Owner owner) :
                            global::System.Threading.Tasks.Sources.IValueTaskSource
                        {
                            private Action<object?>? _continuation;
                            private object? _state;
                            private short _version;
                            private int _signaled;

                            internal ValueTask WaitAsync()
                            {
                                unchecked { _version++; }
                                Volatile.Write(ref _signaled, 0);
                                return new ValueTask(this, _version);
                            }

                            internal void Wake()
                            {
                                var continuation = Interlocked.Exchange(ref _continuation, null)
                                    ?? throw new InvalidOperationException("Unary worker was not parked.");
                                var state = _state;
                                _state = null;
                                Volatile.Write(ref _signaled, 1);
                                continuation(state);
                                // The worker may have parked again. No access here.
                            }

                            private void Validate(short token)
                            {
                                if (token != _version)
                                    throw new InvalidOperationException("Invalid unary worker wake token.");
                            }

                            public global::System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token)
                            {
                                Validate(token);
                                return Volatile.Read(ref _signaled) == 0
                                    ? global::System.Threading.Tasks.Sources.ValueTaskSourceStatus.Pending
                                    : global::System.Threading.Tasks.Sources.ValueTaskSourceStatus.Succeeded;
                            }

                            public void GetResult(short token)
                            {
                                if (GetStatus(token) != global::System.Threading.Tasks.Sources.ValueTaskSourceStatus.Succeeded)
                                    throw new InvalidOperationException("Unary worker wake is still pending.");
                            }

                            public void OnCompleted(Action<object?> continuation, object? state, short token,
                                global::System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
                            {
                                Validate(token);
                                if ((flags & global::System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags.UseSchedulingContext) != 0 ||
                                    _continuation is not null || Volatile.Read(ref _signaled) != 0)
                                    throw new InvalidOperationException("Invalid unary worker wake registration.");
                                // This private await is ConfigureAwait(false) and always
                                // registered under neutral; the compiler box carries it.
                                _state = state;
                                Volatile.Write(ref _continuation, continuation);
                                owner.OnWorkerParked();
                                // No field access after the owner can be re-rented.
                            }
                        }

                        void global::System.Threading.Tasks.Sources.IValueTaskSource.GetResult(short token)
                        {
                            if (_completion.GetStatus(token) == global::System.Threading.Tasks.Sources.ValueTaskSourceStatus.Pending)
                                throw new InvalidOperationException("Unary result has not completed.");
                            try { _completion.GetResult(token); }
                            finally
                            {
                                if (Interlocked.Or(ref _lifetime, ConsumerExited) == ProducerExited)
                                    Return();
                            }
                        }

                        global::System.Threading.Tasks.Sources.ValueTaskSourceStatus
                            global::System.Threading.Tasks.Sources.IValueTaskSource.GetStatus(short token)
                            => _completion.GetStatus(token);

                        void global::System.Threading.Tasks.Sources.IValueTaskSource.OnCompleted(
                            Action<object?> continuation, object? state, short token,
                            global::System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
                            => _completion.OnCompleted(continuation, state, token, flags);

                        private void Return()
                        {
                            // Reset only after the worker rearmed its private wake and the
                            // consumer exited. Clear output exception/continuation/context.
                            _completion.Reset();
                            var home = _home;
                            for (var i = 0; i < Slots.Length; i++)
                            {
                                ref var slot = ref Slots[(home + i) & (Slots.Length - 1)];
                                if (Volatile.Read(ref slot) is null &&
                                    Interlocked.CompareExchange(ref slot, this, null) is null)
                                    return;
                            }
                            // Bounded retention: excess owners are left to GC.
                        }
                    }
                }

            """);
    }
}
