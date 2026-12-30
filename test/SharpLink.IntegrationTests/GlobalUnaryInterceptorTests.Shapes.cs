using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace SharpLink.IntegrationTests;

public sealed partial class GlobalUnaryInterceptorTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TypedCallsAndDirectionalMessagesUseOriginalGeneratedTransports(bool sharedMemory)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var business = new TypedShapeProbe();
        var clientCalls = new ShapeTrace();
        var serverCalls = new ShapeTrace();
        var clientStreamResponse = new ExactResponse<IAsyncEnumerable<int>>(static x => x);
        var serverStreamResponse = new ExactResponse<IAsyncEnumerable<int>>(static x => x);
        var sb = SharpLinkServerBuilder.Create().ReplaceService<ITypedShapeProbe>(business)
            .AddInterceptor(serverCalls)
            .AddInterceptor(SharpLinkInterceptorRegistration.Request<int>(new ExactRequest<int>(static x => x + 2).OnRequest))
            .AddInterceptor(SharpLinkInterceptorRegistration.Response<int>(new ExactResponse<int>(static x => x + 1000).OnResponse))
            .AddInterceptor(SharpLinkInterceptorRegistration.Response<IAsyncEnumerable<int>>(serverStreamResponse.OnResponse))
            .AddInterceptor(SharpLinkInterceptorRegistration.RequestMessages<int>(new ExactRequest<int>(static x => x + 100).OnRequest))
            .AddInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>(new ExactResponse<int>(static x => x + 1).OnResponse))
            .AddInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>(new ExactResponse<int>(static x => x * 2).OnResponse));
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .AddInterceptor(clientCalls)
            .AddInterceptor(SharpLinkInterceptorRegistration.Request<int>(new ExactRequest<int>(static x => x + 1).OnRequest))
            .AddInterceptor(SharpLinkInterceptorRegistration.Response<int>(new ExactResponse<int>(static x => x + 10000).OnResponse))
            .AddInterceptor(SharpLinkInterceptorRegistration.Response<IAsyncEnumerable<int>>(clientStreamResponse.OnResponse))
            .AddInterceptor(SharpLinkInterceptorRegistration.RequestMessages<int>(new ExactRequest<int>(static x => x + 10).OnRequest))
            .AddInterceptor(SharpLinkInterceptorRegistration.RequestMessages<int>(new ExactRequest<int>(static x => x * 2).OnRequest))
            .AddInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>(new ExactResponse<int>(static x => x + 4).OnResponse));
        ConnectTransports(sb, cb, sharedMemory);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ITypedShapeProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        var rpc = proxy.Service;

        Check(await rpc.AddAsync(4, 6, guard.Token) == 11010, "whole-call transforms operate on the typed result");
        await rpc.AckAsync(2, guard.Token);
        Check(business.Acknowledged == 5, "ACK transforms only its actual request");
        Check(await rpc.UploadAsync(4, Items(1, 2), Items("a", "long"), guard.Token) == 11258,
            "the two input directions preserve type, order, producer flow and the unary reply");
        Check(await rpc.UploadSingleAsync(4, Items(1, 2), guard.Token) == 11253,
            "a typed single input still follows the original transport-specific upload path");
        Check((await ReadItemsAsync(rpc.DownloadAsync(3, 2, guard.Token), guard.Token)).SequenceEqual([11, 13]),
            "whole stream and item results are separate and response items unwind in reverse order");
        Check((await ReadItemsAsync(rpc.DuplexAsync(1, Items(1, 2), guard.Token), guard.Token)).SequenceEqual([257, 261]),
            "duplex items use both independent directions");

        try
        {
            // Server awaits a true hold: the client OneWay must finish without a remote acknowledgement.
            await rpc.TellAsync(7).AsTask().WaitAsync(guard.Token);
            Check(await business.Told.Task.WaitAsync(guard.Token) == 10, "plain OneWay preserves request transformations");
        }
        finally { business.ReleaseTell.TrySetResult(); }
        await rpc.TellInputAsync(9, Items(3)).AsTask().WaitAsync(guard.Token);
        Check(await business.InputTold.Task.WaitAsync(guard.Token) == 138,
            "OneWay input hooks send and drain real items without a response");

        Check(clientStreamResponse.Hits == 2 && serverStreamResponse.Hits == 2,
            "whole-stream response transforms run once per output call, never per item");
        Check(clientCalls.Entries.Count == 8 && serverCalls.Entries.Count == 8 &&
              clientCalls.Entries.Select(static e => e.Kind).Distinct().Count() == 5,
            "both chains see all five generated RPC shapes and their ACK/OneWay variants");
        foreach (var c in clientCalls.Entries)
        {
            var s = serverCalls.Entries.Single(e => e.Method == c.Method);
            Check(ReferenceEquals(c.Input, s.Input) && ReferenceEquals(c.Output, s.Output),
                "each endpoint sees the same projected request and logical result type");
        }
        Check(clientCalls.Entries.Count(static e => e.Output == typeof(SharpLinkNoResponse)) == 3,
            "ACK, OneWay, and OneWay with input expose completion, not a byte payload");
        Check(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0, "all caller-side calls exited");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DynamicTypedConfigurationRemainsFrozenDuringPendingUnary(bool sharedMemory)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var source = new PendingReply();
        var service = new TypedShapeProbe { FirstEcho = source.Start };
        var sb = SharpLinkServerBuilder.Create().ReplaceService<ITypedShapeProbe>(service);
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout();
        ConnectTransports(sb, cb, sharedMemory);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ITypedShapeProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        var request = SharpLinkInterceptorRegistration.Request<int>(new ExactRequest<int>(static x => x + 1).OnRequest);
        var oldClient = new ExactResponse<int>(static x => x + 10);
        var oldServer = new ExactResponse<int>(static x => x + 100);
        var skip = new ExactRequest<string>(static x => throw new InvalidOperationException("unexpected string shape"));
        var requestBound = new RequestBoundAround();
        var responseBound = new ResponseBoundAround();
        var pair = new PairAround();
        var cc = ((ISharpLinkTypedInterceptorRegistryProvider)client).TypedInterceptors;
        var sc = ((ISharpLinkTypedInterceptorRegistryProvider)server).TypedInterceptors;
        Check(ReferenceEquals(((ISharpLinkTypedInterceptorRegistryProvider)client).TypedInterceptors, cc) &&
              ReferenceEquals(((ISharpLinkTypedInterceptorRegistryProvider)server).TypedInterceptors, sc),
            "repeated discovery returns the same registries used by live typed calls");
        var plus = cc.Add(request);
        var repeat = cc.Add(request);
        var responseId = cc.Add(SharpLinkInterceptorRegistration.Response<int>(oldClient.OnResponse));
        cc.Add(SharpLinkInterceptorRegistration.Request<string>(skip.OnRequest));
        cc.Add(SharpLinkInterceptorRegistration.AroundRequest<int>(requestBound));
        cc.Add(SharpLinkInterceptorRegistration.AroundResponse<int>(responseBound));
        cc.Add(SharpLinkInterceptorRegistration.Around<int, int>(pair.InvokeAsync));
        sc.Add(SharpLinkInterceptorRegistration.Response<int>(oldServer.OnResponse));
        var snapshot = cc.GetSnapshot();

        var pending = proxy.Service.EchoAsync(10, guard.Token);
        try
        {
            await source.Registered.Task.WaitAsync(guard.Token);
            Check(!pending.IsCompleted && plus != repeat && service.LastEcho == 18,
                "distinct registrations, then fixed-request, fixed-response and fixed-pair adapters select the proper int call");
            Check(cc.SetEnabled(plus, false) && cc.Remove(repeat) && cc.Move(responseId, 0) &&
                  cc.Replace(responseId, SharpLinkInterceptorRegistration.Response<int>(new ExactResponse<int>(static x => x * 2).OnResponse)),
                "mutations retain existing IDs and can change independent registrations");
            sc.Clear();
            sc.Add(SharpLinkInterceptorRegistration.Response<int>(new ExactResponse<int>(static x => x + 1).OnResponse));
            Check(snapshot.Count == 7 && snapshot[0].Id == plus && snapshot[0].Enabled && snapshot[1].Id == repeat,
                "the previous configuration is immutable");
            Check(cc.GetSnapshot()[0].Id == responseId && !cc.GetSnapshot().Single(x => x.Id == plus).Enabled,
                "the published configuration reports moves, removal and disabled status");
            Check(await proxy.Service.EchoAsync(10, guard.Token) == 34 && service.LastEcho == 16,
                "the next invocation sees both newly published plans while the old call is still pending");
        }
        finally { source.Complete(20); }
        Check(await pending.AsTask().WaitAsync(guard.Token) == 130 && source.Consumptions == 1,
            "both old response plans finish exactly once after publication");
        Check(oldClient.Hits == 1 && oldServer.Hits == 1 && skip.Hits == 0 &&
              requestBound.Hits == 2 && responseBound.Hits == 2 && pair.Hits == 2,
            "each exact shape selects only its matching stages");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChangingTypedConfigurationDoesNotSwitchAnAcceptedOutputStream(bool sharedMemory)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var business = new TypedShapeProbe { HoldSecondDownload = true };
        var sb = SharpLinkServerBuilder.Create().ReplaceService<ITypedShapeProbe>(business);
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout();
        ConnectTransports(sb, cb, sharedMemory);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ITypedShapeProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        var clientOld = new ExactResponse<int>(static x => x + 10);
        var serverOld = new ExactResponse<int>(static x => x + 100);
        var clientRegistry = ((ISharpLinkTypedInterceptorRegistryProvider)client).TypedInterceptors;
        var serverRegistry = ((ISharpLinkTypedInterceptorRegistryProvider)server).TypedInterceptors;
        clientRegistry.Add(SharpLinkInterceptorRegistration.ResponseMessages<int>(clientOld.OnResponse));
        serverRegistry.Add(SharpLinkInterceptorRegistration.ResponseMessages<int>(serverOld.OnResponse));

        var deferred = proxy.Service.DownloadAsync(50, 2, guard.Token);
        clientRegistry.Replace([SharpLinkInterceptorRegistration.ResponseMessages<int>(new ExactResponse<int>(static x => x + 20).OnResponse)]);
        await using var reader = deferred.GetAsyncEnumerator(guard.Token);
        try
        {
            Check(await reader.MoveNextAsync() && reader.Current == 160,
                "building the deferred call captures the caller's generation, before first MoveNext");
            await business.SecondDownloadEntered.Task.WaitAsync(guard.Token);
            serverRegistry.Replace([SharpLinkInterceptorRegistration.ResponseMessages<int>(new ExactResponse<int>(static x => x + 200).OnResponse)]);
            Check((await ReadItemsAsync(proxy.Service.DownloadAsync(1, 1, guard.Token), guard.Token)).SequenceEqual([221]),
                "another call on the same connection sees the new client and server generations");
        }
        finally { business.ReleaseDownload.TrySetResult(); }

        Check(await reader.MoveNextAsync() && reader.Current == 161 && !await reader.MoveNextAsync() &&
              clientOld.Hits == 2 && serverOld.Hits == 2, "the old call keeps both item plans for its entire lifetime");
        Check(((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0, "both logical calls closed after exact enumeration");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TypedDuplexReplacementAndEarlyConsumerExitKeepTheOriginalProducerBoundary(bool sharedMemory)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var business = new TypedShapeProbe();
        var sb = SharpLinkServerBuilder.Create().ReplaceService<ITypedShapeProbe>(business);
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .AddInterceptor(SharpLinkInterceptorRegistration.RequestMessages<int>(new ExactRequest<int>(static x => x + 1).OnRequest));
        ConnectTransports(sb, cb, sharedMemory);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ITypedShapeProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        var started = 0;
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<int> Input([EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref started);
            try
            {
                yield return 5;
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally { exited.TrySetResult(); }
        }

        var current = ((ISharpLinkTypedInterceptorRegistryProvider)client).TypedInterceptors;
        var replaced = current.Add(SharpLinkInterceptorRegistration.Response<IAsyncEnumerable<int>>(
            new ExactResponse<IAsyncEnumerable<int>>(static _ => Items(211)).OnResponse));
        Check((await ReadItemsAsync(proxy.Service.DuplexAsync(1, Input(), guard.Token), guard.Token)).SequenceEqual([211]) &&
              started == 0 && business.DuplexStarts == 0,
            "replacing the result returned by next does not begin the discarded dispatcher or producer");
        Check(current.Remove(replaced), "restore the real transport path");
        var observed = new ExactResponse<int>(static x => x + 100);
        current.Add(SharpLinkInterceptorRegistration.ResponseMessages<int>(observed.OnResponse));

        await using (var reader = proxy.Service.DuplexAsync(1, Input(), guard.Token).GetAsyncEnumerator())
        {
            Check(await reader.MoveNextAsync() && reader.Current == 107 && observed.Hits == 1,
                "the consumer asks for and transforms just one real output item");
        }
        await exited.Task.WaitAsync(guard.Token);
        await business.DuplexExited.Task.WaitAsync(guard.Token);
        Check(started == 1 && observed.Hits == 1 && ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
              await proxy.Service.EchoAsync(8, guard.Token) == 8,
            "early disposal halts the input producer and drains the handler; the same session remains usable");
    }

    private sealed class ShapeTrace : ISharpLinkInterceptor
    {
        internal ConcurrentQueue<(RpcMethodKind Kind, long Method, Type Input, Type Output)> Entries { get; } = new();

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Entries.Enqueue((context.Method.Kind, context.Method.MethodId, typeof(TRequest), typeof(TResponse)));
            return next.InvokeAsync(request);
        }
    }

    private sealed class ExactRequest<T>(Func<T, T> transform)
    {
        internal int Hits;
        public T OnRequest(T request, SharpLinkUnaryCallContext context)
        {
            Interlocked.Increment(ref Hits);
            return transform(request);
        }
    }

    private sealed class ExactResponse<T>(Func<T, T> transform)
    {
        internal int Hits;
        public T OnResponse(T response, SharpLinkUnaryCallContext context)
        {
            Interlocked.Increment(ref Hits);
            return transform(response);
        }
    }

    private sealed class RequestBoundAround : ISharpLinkInterceptor
    {
        internal int Hits;
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Interlocked.Increment(ref Hits);
            Check(typeof(TRequest) == typeof(int), "the registration fixes the request type");
            Unsafe.As<TRequest, int>(ref request) += 1;
            return next.InvokeAsync(request);
        }
    }

    private sealed class ResponseBoundAround : ISharpLinkInterceptor
    {
        internal int Hits;
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Interlocked.Increment(ref Hits);
            Check(typeof(TResponse) == typeof(int), "the registration fixes the response type");
            Check(typeof(TRequest) == typeof(int), "the request side is open in the public interface");
            Unsafe.As<TRequest, int>(ref request) += 2;
            return next.InvokeAsync(request);
        }
    }

    private sealed class PairAround
    {
        internal int Hits;
        public ValueTask<int> InvokeAsync(int request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<int, int> next)
        {
            Interlocked.Increment(ref Hits);
            return next.InvokeAsync(request + 3);
        }
    }

    private static async IAsyncEnumerable<T> Items<T>(params T[] items)
    {
        foreach (var item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }

    private static async Task<List<T>> ReadItemsAsync<T>(IAsyncEnumerable<T> source, CancellationToken token)
    {
        var items = new List<T>();
        await foreach (var item in source.WithCancellation(token).ConfigureAwait(false))
            items.Add(item);
        return items;
    }
}

[RpcContract]
public interface ITypedShapeProbe : IService
{
    ValueTask<int> EchoAsync(int request, CancellationToken cancellationToken);
    ValueTask<int> AddAsync(int first, int second, CancellationToken cancellationToken);
    ValueTask AckAsync(int request, CancellationToken cancellationToken);
    ValueTask<int> UploadAsync(int seed, IAsyncEnumerable<int> numbers, IAsyncEnumerable<string> labels, CancellationToken cancellationToken);
    ValueTask<int> UploadSingleAsync(int seed, IAsyncEnumerable<int> numbers, CancellationToken cancellationToken);
    IAsyncEnumerable<int> DownloadAsync(int start, int count, CancellationToken cancellationToken);
    IAsyncEnumerable<int> DuplexAsync(int seed, IAsyncEnumerable<int> numbers, CancellationToken cancellationToken);

    [Oneway]
    [NonCancellable]
    ValueTask TellAsync(int request);

    [Oneway]
    [NonCancellable]
    ValueTask TellInputAsync(int seed, IAsyncEnumerable<int> numbers);
}

[RpcService]
public sealed class TypedShapeProbe : ITypedShapeProbe
{
    internal Func<ValueTask<int>>? FirstEcho;
    internal bool HoldSecondDownload;
    internal int LastEcho;
    internal int Acknowledged;
    internal int DownloadStarts;
    internal int DuplexStarts;
    internal readonly TaskCompletionSource DuplexExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<int> Told = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<int> InputTold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource ReleaseTell = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource SecondDownloadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource ReleaseDownload = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<int> EchoAsync(int request, CancellationToken cancellationToken)
    {
        LastEcho = request;
        return Interlocked.Exchange(ref FirstEcho, null) is { } first ? first() : ValueTask.FromResult(request);
    }

    public ValueTask<int> AddAsync(int first, int second, CancellationToken cancellationToken)
        => ValueTask.FromResult(first + second);

    public ValueTask AckAsync(int request, CancellationToken cancellationToken)
    {
        Acknowledged = request;
        return ValueTask.CompletedTask;
    }

    public async ValueTask<int> UploadAsync(int seed, IAsyncEnumerable<int> numbers,
        IAsyncEnumerable<string> labels, CancellationToken cancellationToken)
    {
        var result = seed;
        await foreach (var item in numbers.WithCancellation(cancellationToken))
            result += item;
        await foreach (var item in labels.WithCancellation(cancellationToken))
            result += item.Length;
        return result;
    }

    public async ValueTask<int> UploadSingleAsync(int seed, IAsyncEnumerable<int> numbers, CancellationToken cancellationToken)
    {
        await foreach (var item in numbers.WithCancellation(cancellationToken))
            seed += item;
        return seed;
    }

    public async IAsyncEnumerable<int> DownloadAsync(int start, int count, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref DownloadStarts);
        for (var i = 0; i < count; i++)
        {
            if (HoldSecondDownload && start == 50 && i == 1)
            {
                SecondDownloadEntered.TrySetResult();
                await ReleaseDownload.Task.WaitAsync(cancellationToken);
            }
            yield return start + i;
        }
    }

    public async IAsyncEnumerable<int> DuplexAsync(int seed, IAsyncEnumerable<int> numbers,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref DuplexStarts);
        try
        {
            await foreach (var item in numbers.WithCancellation(cancellationToken))
                yield return seed + item;
        }
        finally { DuplexExited.TrySetResult(); }
    }

    public async ValueTask TellAsync(int request)
    {
        Told.TrySetResult(request);
        await ReleaseTell.Task;
    }

    public async ValueTask TellInputAsync(int seed, IAsyncEnumerable<int> numbers)
    {
        await foreach (var item in numbers)
            seed += item;
        InputTold.TrySetResult(seed);
    }
}
