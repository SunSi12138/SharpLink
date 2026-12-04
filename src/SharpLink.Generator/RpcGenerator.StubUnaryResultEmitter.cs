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

                    private sealed class Owner : global::System.Threading.Tasks.Sources.IValueTaskSource
                    {
                        private const int Shards = 8;
                        private const int SlotsPerShard = 8;
                        private const int ProducerExited = 1;
                        private const int ConsumerExited = 2;
                        private static readonly Owner?[] Slots = new Owner?[Shards * SlotsPerShard];
                        private static readonly ContextCallback CompleteContext = static state => ((Owner)state!).Complete();
                        private global::System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<bool> _completion;
                        private readonly Action _resume;
                        private ValueTask<TResult> _task;
                        private IRpcCodec<TResult>? _codec;
                        private IBufferWriter<byte>? _output;
                        private ExecutionContext? _context;
                        private bool _responseNullable;
                        private int _home;
                        private int _lifetime;

                        private Owner() => _resume = Resume;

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
                            // The source contract allows completion during registration.
                            // The output ValueTask has not escaped; no consumer can rent
                            // this owner again before Start returns.
                            task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(owner._resume);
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

                        private void Resume()
                        {
                            var context = _context!;
                            _context = null;
                            ExecutionContext.Run(context, CompleteContext, this);
                            // The callback can return this instance. No field access here.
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
                                // Drop user/runtime references before signaling, since
                                // the server can consume the completion inline.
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
                                // Never reset a core while SetResult/SetException is
                                // still invoking its consumer continuation.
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
                            => _completion.OnCompleted(continuation, state, token, flags);

                        private void Return()
                        {
                            // Reset clears exception, consumer continuation and captured
                            // context before making the owner visible to another RPC.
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
