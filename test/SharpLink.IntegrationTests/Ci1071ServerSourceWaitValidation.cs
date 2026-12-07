using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

// Qualification fixture only; it is not part of the product commit.
public sealed class Ci1071ServerSourceWaitValidation
{
    private static readonly AsyncLocal<string?> Ambient = new();
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Test]
    [NotInParallel]
    public async Task PrepareAndHoldRealTcpOutputForBothReceiptAndSamplingModes()
    {
        foreach (var sampled in new[] { false, true })
        foreach (var source in new[] { false, true })
        {
            await CheckAsync(sampled, source, FailureKind.None);
            await CheckAsync(sampled, source, FailureKind.Fault);
            await CheckAsync(sampled, source, FailureKind.Cancellation);
        }
        await CheckNeverEnumeratedAsync();
    }

    private enum FailureKind { None, Fault, Cancellation }

    private static async Task CheckAsync(bool sampled, bool source, FailureKind failure)
    {
        using var listener = sampled ? new ActivityListener
        {
            ShouldListenTo = static s => ReferenceEquals(s, SharpLinkTelemetry.ClientActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
        } : null;
        if (listener is not null) ActivitySource.AddActivityListener(listener);

        var gate = new GateInterceptor(source);
        await using var harness = await InterceptorHarness.CreateAsync(gate);
        using var caller = new CancellationTokenSource();
        var original = Ambient.Value;
        IAsyncEnumerator<string?>? enumerator = null;
        Task<bool>? first = null;
        try
        {
            Ambient.Value = "source launch";
            enumerator = harness.Service.OptionalNullStreamAsync().GetAsyncEnumerator();
            first = enumerator.MoveNextAsync().AsTask();
            await gate.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
            if (source) await gate.Registered.Task.WaitAsync(Bound).ConfigureAwait(false);
            Check(!first.IsCompleted, "the real output's first MoveNext must suspend");
            Ambient.Value = "waiting caller";
            // The old invocation must use its captured interceptor generation.
            harness.Client.ReplaceInterceptors([]);

            if (failure == FailureKind.None)
            {
                await gate.SucceedThroughNextAsync().ConfigureAwait(false);
                Check(await first.WaitAsync(Bound).ConfigureAwait(false) && enumerator.Current is null,
                    "generated TCP call lost its expected nullable item");
                Check(!await enumerator.MoveNextAsync().AsTask().WaitAsync(Bound).ConfigureAwait(false),
                    "generated TCP call must reach clean EOF");
                Check(gate.NextCalls == 1, "terminal must execute once");
            }
            else
            {
                var fault = failure == FailureKind.Fault
                    ? (Exception)new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "held source failed")
                    : new OperationCanceledException(caller.Token);
                if (failure == FailureKind.Cancellation) caller.Cancel();
                gate.Fail(fault);
                Exception? observed = null;
                try { _ = await first.WaitAsync(Bound).ConfigureAwait(false); }
                catch (Exception exception) { observed = exception; }
                Check(ReferenceEquals(fault, observed), "the exact source error must reach the public enumeration");
                if (failure == FailureKind.Cancellation)
                    Check(observed is OperationCanceledException cancelled &&
                          cancelled.CancellationToken == caller.Token, "original cancellation token was replaced");
                Check(gate.NextCalls == 0, "failed source must not invoke the terminal");
            }

            if (source) Check(gate.RegistrationCount == 1 && gate.ConsumptionCount == 1,
                "the original user-owned source must have one registration and consumption");
            Check(Ambient.Value == "waiting caller", "completion must not replace caller ambient context");
        }
        finally
        {
            gate.CompleteIfUnreleased();
            try
            {
                // Do not try to dispose an iterator while its pending first move still owns it.
                if (first is { IsCompleted: false })
                {
                    try { _ = await first.WaitAsync(Bound).ConfigureAwait(false); }
                    catch (Exception) { } // Preserve the test body's terminal observation.
                }
                if (enumerator is not null && first is { IsCompleted: true })
                    await enumerator.DisposeAsync().AsTask().WaitAsync(Bound).ConfigureAwait(false);
            }
            finally { Ambient.Value = original; }
        }
    }

    private static async Task CheckNeverEnumeratedAsync()
    {
        var gate = new GateInterceptor(useSource: true);
        await using var harness = await InterceptorHarness.CreateAsync(gate);
        var original = Ambient.Value;
        try
        {
            Ambient.Value = "source launch";
            var unused = harness.Service.OptionalNullStreamAsync();
            Check(!gate.Entered.Task.IsCompleted && gate.RegistrationCount == 0,
                "a generated stream must not launch its interceptor before enumeration");

            await using var reader = unused.GetAsyncEnumerator();
            var held = reader.MoveNextAsync(); // Initiate, but do not consume the public receipt.
            try
            {
                await gate.Registered.Task.WaitAsync(Bound).ConfigureAwait(false);
                Check(!held.IsCompleted, "the held first move must be genuinely pending");
                gate.SucceedWithoutNetwork();
                await gate.Consumed.Task.WaitAsync(Bound).ConfigureAwait(false);
                Check(SpinWait.SpinUntil(() => held.IsCompleted, Bound), "the held public receipt must complete");
                Check(gate.RegistrationCount == 1 && gate.ConsumptionCount == 1,
                    "the chain must consume the original source independently of the held public result");
                Check(!held.GetAwaiter().GetResult(), "the local empty result must preserve EOF");
            }
            finally { gate.CompleteIfUnreleased(); }
        }
        finally
        {
            gate.CompleteIfUnreleased();
            Ambient.Value = original;
        }
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private sealed class GateInterceptor(bool useSource) : ISharpLinkClientInterceptor, IValueTaskSource<SharpLinkClientInvocationResult>
    {
        private ManualResetValueTaskSourceCore<SharpLinkClientInvocationResult> _source = new() { RunContinuationsAsynchronously = true };
        private readonly TaskCompletionSource<SharpLinkClientInvocationResult> _task = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ExecutionContext? _executionContext;
        private SharpLinkClientInvocationContext? _context;
        private SharpLinkClientInvocationDelegate? _next;
        private int _released;
        private int _registrations;
        private int _consumptions;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Consumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int NextCalls { get; private set; }
        internal int RegistrationCount => Volatile.Read(ref _registrations);
        internal int ConsumptionCount => Volatile.Read(ref _consumptions);

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            Check(context.Method.Kind == RpcMethodKind.ServerStreaming && !context.Method.HasMethodTimeout,
                "this probe must use untimed ServerStreaming");
            _context = context;
            _next = next;
            _executionContext = ExecutionContext.Capture() ?? throw new InvalidOperationException("missing launch context");
            Entered.SetResult();
            return useSource ? new ValueTask<SharpLinkClientInvocationResult>(this, _source.Version) : new(_task.Task);
        }

        internal async Task SucceedThroughNextAsync()
        {
            ValueTask<SharpLinkClientInvocationResult> terminal = default;
            ExecutionContext.Run(_executionContext!, _ =>
            {
                NextCalls++;
                terminal = _next!(_context!);
            }, null);
            Succeed(await terminal.ConfigureAwait(false));
        }

        internal void SucceedWithoutNetwork() => Succeed(new SharpLinkClientInvocationResult(LocalStream()));

        private static async IAsyncEnumerable<string?> LocalStream()
        {
            await Task.CompletedTask;
            yield break;
        }

        private void Succeed(SharpLinkClientInvocationResult result)
        {
            Check(Interlocked.Exchange(ref _released, 1) == 0, "double publish");
            if (useSource) _source.SetResult(result);
            else _task.SetResult(result);
        }

        internal void Fail(Exception exception)
        {
            Check(Interlocked.Exchange(ref _released, 1) == 0, "double publish");
            if (useSource) _source.SetException(exception);
            else _task.SetException(exception);
        }

        internal void CompleteIfUnreleased()
        {
            if (!Entered.Task.IsCompleted || Interlocked.Exchange(ref _released, 1) != 0) return;
            var result = new SharpLinkClientInvocationResult(LocalStream());
            if (useSource) _source.SetResult(result);
            else _task.TrySetResult(result);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Check(Interlocked.Increment(ref _registrations) == 1, "source awaited twice");
            _source.OnCompleted(continuation, state, token, flags);
            Registered.SetResult();
        }
        public SharpLinkClientInvocationResult GetResult(short token)
        {
            try
            {
                Check(Interlocked.Increment(ref _consumptions) == 1, "source consumed twice");
                Check(Ambient.Value == "source launch", "original source was consumed outside its launch context");
                return _source.GetResult(token);
            }
            finally { Consumed.TrySetResult(); }
        }
    }
}
