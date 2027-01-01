using System.Runtime.Loader;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed record EmitLifetime(WeakReference Type, WeakReference Assembly, WeakReference Context, Task Unloading)
    {
        internal bool Alive => Type.IsAlive || Assembly.IsAlive || Context.IsAlive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EmitLifetime ObserveEmitPlan(DynamicMethodPlan product)
    {
        var type = product.GetValueType(product.Schema.ResponseTypeIndex);
        var context = AssemblyLoadContext.GetLoadContext(type.Assembly)!;
        Check(context.IsCollectible && type.Assembly.IsCollectible, "Expected a plan-local product DTO.");
        var unloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Unloading += _ => unloading.TrySetResult();
        return new(new(type), new(type.Assembly), new(context), unloading.Task);
    }

    private static async Task CollectEmitReferences(Func<bool> alive, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 20 && alive(); attempt++)
        {
            await Task.Delay(10, ct);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    private static Task WithEmitView(Func<SharpLinkDynamicClient, EmitV5Service, CancellationToken, Task> test)
        => WithEmitView((view, service, _, _, ct) => test(view, service, ct));

    private static async Task WithEmitView(
        Func<SharpLinkDynamicClient, EmitV5Service, SharpLinkNode, PeerSession, CancellationToken, Task> test)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var pipe = "n5-emit-" + Guid.NewGuid().ToString("N");
        var service = new EmitV5Service();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe)
            .AllowAnonymous("in").AllowDiscovery("in").Build();
        await using var registration = await server.CreateServiceAsync<IEmitV5>(service, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("out", ct);
        var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(IEmitV5), ct);
        await test(view, service, client, peer, ct);
        GC.KeepAlive(view);
    }

    [Test]
    public Task DormantAndFinishedEmitHandlesDoNotRootDisposedPlans() => WithEmitView(async (view, service, ct) =>
    {
        var roots = new List<object>();
        var probes = new Dictionary<string, EmitLifetime>();
        foreach (var mode in new[] { "dormant", "claimed", "disposed", "eof", "arguments", "prefix", "fault" })
        {
            using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
            roots.Add(plan);
            var product = plan.BindMethod("ProductAsync");
            var lifetime = ObserveEmitPlan(product);
            probes.Add(mode, lifetime);
            var products = plan.BindMethod("ProductsAsync");
            var output = mode is "arguments" or "prefix" or "fault"
                ? products.InvokeServerStreamingAsync(products.CreateArguments(mode == "fault"), ct)
                : plan.BindMethod("EmptyAsync").InvokeServerStreamingAsync(cancellationToken: ct);
            roots.Add(output);
            if (mode is "dormant" or "arguments") continue;
            var reader = output.GetAsyncEnumerator(ct);
            roots.Add(reader);
            if (mode == "claimed") continue;
            if (mode is "prefix" or "fault")
            {
                Check(await reader.MoveNextAsync() && reader.Current is ITuple, "Missing emitted product.");
                plan.Dispose();
                Check(!lifetime.Unloading.IsCompleted, "Unload started with an active reader.");
                if (mode == "fault")
                {
                    await ExpectAsync<SharpLinkException>(() => reader.MoveNextAsync().AsTask(),
                        e => e.Code == SharpLinkErrorCode.RemoteError);
                    continue;
                }
            }
            else
            {
                Check(!await reader.MoveNextAsync(), "Expected an empty scalar stream.");
                if (mode == "eof") continue;
            }
            await reader.DisposeAsync();
            await reader.DisposeAsync();
        }

        await CollectEmitReferences(() => probes.Values.Any(p => p.Alive), ct);
        foreach (var (mode, probe) in probes)
            Check(probe.Unloading.IsCompleted && !probe.Alive,
                $"{mode} retained Emit objects: type={probe.Type.IsAlive}, assembly={probe.Assembly.IsAlive}, context={probe.Context.IsAlive}.");
        Check(service.EmptyCalls == 2, "A dormant output reached user code.");
        GC.KeepAlive(roots);
    });

    [Test]
    public Task UnusedEmitStreamsReleaseArgumentsEvenWhilePlanStaysOpen() => WithEmitView(async (view, _, ct) =>
    {
        using var emit = new SharpLinkEmitClient(view);
        var range = emit.BindMethod("RangeAsync");
        var lifetime = ObserveEmitPlan(emit.BindMethod("ProductAsync"));
        var dropped = Open(range, false, ct).Arguments;
        var (disposed, reader) = Open(range, true, ct);
        await reader!.DisposeAsync();
        await CollectEmitReferences(() => dropped.IsAlive || disposed.IsAlive, ct);
        Check(!dropped.IsAlive && !disposed.IsAlive, "An unused call kept its arguments on the live plan.");
        await using var active = range.InvokeServerStreamingAsync(range.CreateArguments(1), ct).GetAsyncEnumerator(ct);
        Check(await active.MoveNextAsync() && active.Current is 0 && !await active.MoveNextAsync(),
            "Discarding an unused invocation closed the plan.");
        emit.Dispose();
        await CollectEmitReferences(() => lifetime.Alive, ct);
        Check(!lifetime.Alive, "A terminal reader retained a directly compiled client.");
        GC.KeepAlive(reader);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (WeakReference Arguments, IAsyncEnumerator<object?>? Reader) Open(
            DynamicMethodPlan range, bool claim, CancellationToken ct)
        {
            var arguments = range.CreateArguments(1);
            var output = range.InvokeServerStreamingAsync(arguments, ct);
            return (new(arguments), claim ? output.GetAsyncEnumerator(ct) : null);
        }
    });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task PausedEmitReaderReleasesPlanAfterCancellationOrDisconnect(bool disconnect)
        => WithEmitView(async (view, _, _, peer, ct) =>
    {
        using var cancel = new CancellationTokenSource();
        using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var lifetime = ObserveEmitPlan(plan.BindMethod("ProductAsync"));
        var range = plan.BindMethod("RangeAsync");
        await using var reader = range.InvokeServerStreamingAsync(range.CreateArguments(100), ct)
            .GetAsyncEnumerator(cancel.Token);
        Check(await reader.MoveNextAsync() && reader.Current is 0, "Missing first scalar.");

        using var other = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var dto = ObserveEmitPlan(other.BindMethod("ProductAsync"));
        var products = other.BindMethod("ProductsAsync");
        await using var product = products.InvokeServerStreamingAsync(products.CreateArguments(false), cancel.Token)
            .GetAsyncEnumerator();
        Check(await product.MoveNextAsync() && product.Current is ITuple, "Missing first product.");
        plan.Dispose();
        other.Dispose();
        Check(!lifetime.Unloading.IsCompleted && !dto.Unloading.IsCompleted, "Paused readers still own live calls.");
        if (disconnect)
        {
            peer.Abort();
            await peer.Completion.WaitAsync(ct);
        }
        else await cancel.CancelAsync();

        // Neither DisposeAsync nor another MoveNext can be required to retire
        // the native call, or to release the captured argument DTO.
        await Task.WhenAll(lifetime.Unloading, dto.Unloading).WaitAsync(ct);
        await CollectEmitReferences(() => lifetime.Alive, ct);
        Check(!lifetime.Alive && reader.Current is 0, "A closed scalar reader retained a plan or lost Current.");
        Check(dto.Type.IsAlive && product.Current is ITuple, "Native cleanup cleared a user-visible DTO.");
        await product.DisposeAsync();
        await CollectEmitReferences(() => dto.Alive, ct);
        Check(!dto.Alive, "A disposed reader still retained its product.");
        if (disconnect)
            await ExpectAsync<SharpLinkException>(() => reader.MoveNextAsync().AsTask(),
                e => e.Code == SharpLinkErrorCode.Unavailable);
        else await ExpectAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask(), _ => true);
    });

    [Test]
    public Task EmitLeaseWaitsForReplacementReaderDisposalAfterCancellation()
        => WithEmitView(async (view, _, client, _, ct) =>
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exits = 0;
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<object?, IAsyncEnumerable<object?>>(
            (_, _, _) => ValueTask.FromResult(Replacement()))], outbound: true, cancellationToken: ct);
        using var cancel = new CancellationTokenSource();
        using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var lifetime = ObserveEmitPlan(plan.BindMethod("ProductAsync"));
        await using var reader = plan.BindMethod("EmptyAsync").InvokeServerStreamingAsync(cancellationToken: cancel.Token)
            .GetAsyncEnumerator();
        try
        {
            Check(await reader.MoveNextAsync() && reader.Current is 42, "Missing replacement output.");
            var next = reader.MoveNextAsync().AsTask();
            await entered.Task.WaitAsync(ct);
            plan.Dispose();
            await cancel.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => next.WaitAsync(ct), _ => !ct.IsCancellationRequested);
            await reader.DisposeAsync();
            Check(!lifetime.Unloading.IsCompleted && !disposing.Task.IsCompleted,
                "Logical cancellation released a still executing reader.");
            resume.TrySetResult();
            await disposing.Task.WaitAsync(ct);
            Check(!lifetime.Unloading.IsCompleted, "The plan unloaded while DisposeAsync was blocked.");
        }
        finally
        {
            resume.TrySetResult();
            release.TrySetResult();
        }
        await lifetime.Unloading.WaitAsync(ct);
        await CollectEmitReferences(() => lifetime.Alive, ct);
        Check(!lifetime.Alive && exits == 1, "Replacement cleanup retained or disposed the stream twice.");
        await CheckSharedEmitDisposal(view, client, ct);
        async IAsyncEnumerable<object?> Replacement()
        {
            try
            {
                yield return 42;
                entered.TrySetResult();
                await resume.Task.WaitAsync(ct);
                yield return 43;
            }
            finally
            {
                disposing.TrySetResult();
                await release.Task.WaitAsync(ct);
                Interlocked.Increment(ref exits);
            }
        }
    });

    [Test]
    public Task EmitDuplexCancellationWaitsForPhysicalProducerExitBeforeUnload() => WithEmitView(async (view, service, ct) =>
    {
        var (lifetime, reader) = await CancelDuplex(view, ct);
        await lifetime.Unloading.WaitAsync(ct);
        await CollectEmitReferences(() => lifetime.Alive, ct);
        Check(!lifetime.Alive && service.Joined == 1, "Cancelled duplex retained or replayed its invocation.");
        GC.KeepAlive(reader);
    });

    private static async Task<(EmitLifetime, IAsyncEnumerator<object?>)> CancelDuplex(SharpLinkDynamicClient view,
        CancellationToken ct)
    {
        using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var lifetime = ObserveEmitPlan(plan.BindMethod("ProductAsync"));
        var join = plan.BindMethod("JoinAsync");
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = OutputInputs(Held(), Empty());
        var output = join.InvokeDuplexAsync(join.CreateArguments(5), inputs, ct);
        inputs.Clear();
        await using var reader = output.GetAsyncEnumerator(cancel.Token);
        try
        {
            Check(await reader.MoveNextAsync() && reader.Current is 12, "Lost the captured input or offset.");
            var next = reader.MoveNextAsync().AsTask();
            await entered.Task.WaitAsync(ct);
            plan.Dispose();
            cancel.Cancel();
            await ExpectAsync<OperationCanceledException>(() => next.WaitAsync(ct), _ => !ct.IsCancellationRequested);
            await reader.DisposeAsync();
            await cancelled.Task.WaitAsync(ct);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Check(!lifetime.Unloading.IsCompleted && lifetime.Type.IsAlive && lifetime.Context.IsAlive,
                "Plan released before the blocked input returned.");
            allowReturn.TrySetResult();
            await disposing.Task.WaitAsync(ct);
            Check(!lifetime.Unloading.IsCompleted, "Plan released during input disposal.");
        }
        finally
        {
            allowReturn.TrySetResult();
            allowDispose.TrySetResult();
        }
        return (lifetime, reader);

        async IAsyncEnumerable<object?> Held([EnumeratorCancellation] CancellationToken token = default)
        {
            try
            {
                yield return 7;
                using var signal = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await allowReturn.Task.WaitAsync(ct);
                // Return a value after cancellation so the native sink must
                // stop pulling and call DisposeAsync on this suspended iterator.
                yield return 8;
            }
            finally
            {
                disposing.TrySetResult();
                await allowDispose.Task.WaitAsync(ct);
            }
        }

        static async IAsyncEnumerable<object?> Empty()
        {
            await Task.Yield();
            yield break;
        }
    }

    private sealed class HeldEmitInterceptor : ISharpLinkInterceptor
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Entered.TrySetResult();
            await Resume.Task;
            return await next.InvokeAsync(request);
        }
    }

    [Test]
    [Arguments(nameof(IEmitV5.ProductAsync))]
    [Arguments(nameof(IEmitV5.SumAsync))]
    [Arguments(nameof(IEmitV5.PostAsync))]
    public Task EmitScalarLeaseWaitsForCancelledInterceptorExit(string method)
        => WithEmitView(async (view, service, client, _, ct) =>
    {
        var held = new HeldEmitInterceptor();
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around(held)],
            outbound: true, cancellationToken: ct);
        using var cancel = new CancellationTokenSource();
        using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var lifetime = ObserveEmitPlan(plan.BindMethod("ProductAsync"));
        var bound = plan.BindMethod(method);
        var call = (method switch
        {
            nameof(IEmitV5.SumAsync) => bound.InvokeClientStreamingAsync(bound.CreateArguments(5),
                OutputInputs(Empty(), Empty()), cancel.Token),
            nameof(IEmitV5.PostAsync) => bound.InvokeClientStreamingAsync(null,
                new Dictionary<string, IAsyncEnumerable<object?>> { ["values"] = Empty() }, cancel.Token),
            _ => bound.InvokeAsync(cancellationToken: cancel.Token)
        }).AsTask();
        try
        {
            await held.Entered.Task.WaitAsync(ct);
            plan.Dispose();
            await cancel.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => call.WaitAsync(ct),
                error => error.CancellationToken == cancel.Token);
            Check(!lifetime.Unloading.IsCompleted, "Emit unloaded before the cancelled scalar interceptor exited.");
        }
        finally { held.Resume.TrySetResult(); }
        await lifetime.Unloading.WaitAsync(ct);
        await CollectEmitReferences(() => lifetime.Alive, ct);
        Check(!lifetime.Alive && !service.Posted.Task.IsCompleted, "The late continuation retained or sent the call.");

        static async IAsyncEnumerable<object?> Empty() { await Task.Yield(); yield break; }
    });

    private static async Task CheckSharedEmitDisposal(SharpLinkDynamicClient view, SharpLinkNode client, CancellationToken ct)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int exits = 0;
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<object?, IAsyncEnumerable<object?>>(
            (_, _, _) => ValueTask.FromResult(Held()))], outbound: true, cancellationToken: ct);
        using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var lifetime = ObserveEmitPlan(plan.BindMethod("ProductAsync"));
        await using var reader = plan.BindMethod("EmptyAsync").InvokeServerStreamingAsync(cancellationToken: ct)
            .GetAsyncEnumerator();
        Check(await reader.MoveNextAsync() && reader.Current is 42, "Expected a paused emitted reader.");
        plan.Dispose();
        var first = reader.DisposeAsync().AsTask();
        Task second;
        try
        {
            await entered.Task.WaitAsync(ct);
            second = reader.DisposeAsync().AsTask();
            Check(!first.IsCompleted && !second.IsCompleted && !lifetime.Unloading.IsCompleted,
                "An overlapping disposer returned before physical exit.");
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(first, second, lifetime.Unloading).WaitAsync(ct);
        Check(exits == 1, "Overlapping disposers ran cleanup twice.");

        async IAsyncEnumerable<object?> Held()
        {
            try { yield return 42; }
            finally
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                Interlocked.Increment(ref exits);
            }
        }
    }
}
