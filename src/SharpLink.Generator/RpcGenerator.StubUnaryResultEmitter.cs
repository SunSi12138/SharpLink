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

                    private sealed class Owner : global::System.Threading.Tasks.Sources.IValueTaskSource, IAsyncStateMachine, IThreadPoolWorkItem
                    {
                        private const int Shards = 8;
                        private const int SlotsPerShard = 8;
                        private const int ProducerExited = 1;
                        private const int ConsumerExited = 2;
                        private static readonly Owner?[] Slots = new Owner?[Shards * SlotsPerShard];
                        private static readonly ContextCallback CompleteContext = static state => ((Owner)state!).Complete();
                        private static readonly Action<object?> OutputCompleted = static _ =>
                            throw new InvalidOperationException("Completion sentinel cannot be invoked.");
                        // Obtain a genuinely unflowed context using a public API. Reference
                        // identity is an optimization hint, not a correctness requirement.
                        private static ExecutionContext? s_neutralContext;
                        private AsyncTaskMethodBuilder _builder;
                        private Action? _resumeFallback;
                        private bool _registering;
                        private bool _builderArmed;
                        private global::System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<bool> _completion;
                        private Action<object?>? _outputContinuation;
                        private object? _outputContinuationState;
                        private ValueTask<TResult> _task;
                        private IRpcCodec<TResult>? _codec;
                        private IBufferWriter<byte>? _output;
                        private ExecutionContext? _context;
                        private bool _responseNullable;
                        private int _home;
                        private int _lifetime;

                        static Owner()
                        {
                            ThreadPool.UnsafeQueueUserWorkItem(static _ =>
                                Volatile.Write(ref s_neutralContext, ExecutionContext.Capture()), 0, preferLocal: false);
                        }

                        private Owner() { }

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
                            // The persistent builder is armed ONLY from the unflowed
                            // neutral context. It must never root a request's AsyncLocals.
                            // A missing/nonidentical neutral snapshot uses the previously
                            // validated delegate-owner path instead.
                            owner._context = ReferenceEquals(context, Volatile.Read(ref s_neutralContext)) ? null : context;
                            owner._registering = true;
                            var result = new ValueTask(owner, owner._completion.Version);
                            // Start isolates synchronous registration's ambient changes.
                            // The result cannot escape until registration returns.
                            owner._builder.Start(ref owner);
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

                        void IAsyncStateMachine.MoveNext()
                        {
                            if (_registering)
                            {
                                _registering = false;
                                var awaiter = _task.ConfigureAwait(false).GetAwaiter();
                                // WriteAsync only enters this path after observing a
                                // pending source. Register even if completion raced the
                                // initial status check, as a normal await would.
                                if (_context is null)
                                {
                                    _builderArmed = true;
                                    var self = this;
                                    // One persistent, reference-type state machine uses
                                    // the public builder's real configured awaiter path.
                                    // Re-arm it directly on rent; no park/wake await.
                                    _builder.AwaitUnsafeOnCompleted(ref awaiter, ref self);
                                }
                                else
                                {
                                    // Non-neutral requests must not be captured by the
                                    // long-lived box. Keep exact context on the owner.
                                    awaiter.UnsafeOnCompleted(_resumeFallback ??= ResumeFallback);
                                }
                                return;
                            }

                            // The neutral compiler box invokes this under its captured
                            // context and restores the producer's context on exit.
                            Complete();
                        }

                        void IAsyncStateMachine.SetStateMachine(IAsyncStateMachine stateMachine)
                        {
                            // The owner is already a stable reference-type state machine.
                            if (!ReferenceEquals(this, stateMachine))
                                throw new InvalidOperationException("Unexpected unary state machine identity.");
                        }

                        private void ResumeFallback()
                        {
                            var context = _context!;
                            _context = null;
                            ExecutionContext.Run(context, CompleteContext, this);
                            // No owner access after publication.
                        }

                        private void Complete()
                        {
                            Exception? failure = null;
                            try
                            {
                                var result = _task.GetAwaiter().GetResult();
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

                                // Core still owns token validation, status and failure,
                                // and all context/scheduler-aware continuations. Publish
                                // the context-free continuation through our own rendezvous.
                                var continuation = Interlocked.Exchange(ref _outputContinuation, OutputCompleted);
                                if (continuation is not null)
                                {
                                    var state = _outputContinuationState;
                                    _outputContinuationState = null;
                                    continuation(state);
                                }
                            }
                            finally
                            {
                                // No re-rent while output publication is still running.
                                // No second builder await is needed: the state machine
                                // has no request fields left and no subsequent work.
                                if (Interlocked.Or(ref _lifetime, ProducerExited) == ConsumerExited)
                                    Return();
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
                        {
                            // Preserve the CLR contract for requested scheduling or
                            // ExecutionContext flow. The generated server's configured
                            // unsafe awaits use None and need neither.
                            if (flags != global::System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags.None)
                            {
                                _completion.OnCompleted(continuation, state, token, flags);
                                return;
                            }

                            ArgumentNullException.ThrowIfNull(continuation);
                            _ = _completion.GetStatus(token); // validate the original version
                            var previous = Volatile.Read(ref _outputContinuation);
                            if (previous is not null && !ReferenceEquals(previous, OutputCompleted))
                                throw new InvalidOperationException("Unary result already has a continuation.");

                            // Publish state before the delegate. Exchange on completion
                            // either claims this registered continuation or publishes the
                            // completed sentinel. Only one side can dispatch it.
                            _outputContinuationState = state;
                            if (previous is null)
                            {
                                previous = Interlocked.CompareExchange(ref _outputContinuation, continuation, null);
                                if (previous is null)
                                    return;
                            }
                            if (!ReferenceEquals(previous, OutputCompleted))
                                throw new InvalidOperationException("Unary result already has a continuation.");

                            // Late registrations must remain asynchronous even if the
                            // result is ready. Use the owner as the actual work item,
                            // matching the core's local-queue preference, without a
                            // fresh delegate wrapper or a new per-rental object.
                            _outputContinuation = continuation;
                            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
                            // The queued consumer may return and re-rent this owner.
                            // No access after queue publication.
                        }

                        void IThreadPoolWorkItem.Execute()
                        {
                            var continuation = _outputContinuation!;
                            var state = _outputContinuationState;
                            _outputContinuation = OutputCompleted;
                            _outputContinuationState = null;
                            continuation(state);
                            // GetResult may already have returned/re-rented the owner.
                            // Never touch fields after invoking the late continuation.
                        }

                        private void Return()
                        {
                            // Clear output exception/continuation/context only after
                            // both publication and consumption exit. The neutral box
                            // never stores a per-request context.
                            _completion.Reset();
                            _outputContinuation = null;
                            _outputContinuationState = null;
                            var home = _home;
                            for (var i = 0; i < Slots.Length; i++)
                            {
                                ref var slot = ref Slots[(home + i) & (Slots.Length - 1)];
                                if (Volatile.Read(ref slot) is null &&
                                    Interlocked.CompareExchange(ref slot, this, null) is null)
                                    return;
                            }
                            // Overflow owners are never rented again. End their private
                            // builder lifetime (including diagnostic task tracking).
                            if (_builderArmed)
                            {
                                _builder.SetResult();
                                _builder = default;
                            }
                        }
                    }
                }

            """);
    }
}
