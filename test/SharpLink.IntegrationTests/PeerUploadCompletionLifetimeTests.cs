using Microsoft.Extensions.Logging;

namespace SharpLink.IntegrationTests;

public sealed class PeerUploadCompletionLifetimeTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task PeerStopJoinsCancellationAfterInputEof(bool reverse, bool duplex)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = new Endpoint();
        using var listenerLog = new BlockingLog(ct);
        using var dialerLog = new BlockingLog(ct);
        var log = reverse ? listenerLog : dialerLog;
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseLoggerFactory(listenerLog)
            .AddService<IPeerUploadCompletion>(endpoint)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseLoggerFactory(dialerLog).UseRequestTimeout().AddService<IPeerUploadCompletion>(endpoint).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var direction = reverse ? pair.Reverse : pair.Forward;
        var owner = Owner(direction.Client);
        var table = direction.Client.PendingCalls;
        var proxy = reverse ? peer.GetProxy<IPeerUploadCompletion>() : client.GetProxy<IPeerUploadCompletion>();
        var entered = Signal();
        var release = Signal();
        CancellationToken producer = default;
        if (await proxy.PingAsync(ct) != 1)
            throw new InvalidOperationException("Could not warm the Peer proxy.");

        var pending = InvokeAsync();
        try
        {
            await endpoint.Eof.Task.WaitAsync(ct);
            // Demand a real EOF-first ordering. The pending RPC still owns its terminal.
            while (table.ActiveInputProducerCount != 0)
                await Task.Delay(1, ct);
            var handle = producer.WaitHandle.SafeWaitHandle;
            if (producer.IsCancellationRequested || pending.IsCompleted || table.ActiveCount == 0)
                throw new InvalidOperationException("EOF prematurely terminated the call.");
            endpoint.Respond.TrySetResult();
            await entered.Task.WaitAsync(ct);
            if (await pending.WaitAsync(TimeSpan.FromSeconds(10), ct) != 42)
                throw new InvalidOperationException("Unexpected upload or duplex result.");
            if (await proxy.PingAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct) != 1)
                throw new InvalidOperationException("Unexpected Ping after successful completion.");

            var stopping = owner.StopAsync().AsTask();
            while (direction.Client.Session.IsConnected)
                await Task.Delay(1, ct);
            RequireHeld();
            release.TrySetResult();
            // The endpoint that owns the producer also owns its diagnostic.
            await log.Entered.Task.WaitAsync(ct);
            RequireHeld();
            log.Release.TrySetResult();
            await stopping.WaitAsync(ct);
            if (!handle.IsClosed || direction.Client.ActiveCallCount != 0 ||
                owner.FrameworkTaskSnapshotForDiagnostics is not { IsDrained: true, ActiveTasks: 0, RetainedFailures: 0 })
                throw new InvalidOperationException("Stop failed to reclaim the producer or its cancellation source.");

            void RequireHeld()
            {
                var operation = duplex ? "DuplexStreamingInvoker" : "ClientStreamingProducer";
                if (stopping.IsCompleted || handle.IsClosed || !producer.IsCancellationRequested ||
                    direction.Client.ActiveCallCount == 0 ||
                    !owner.FrameworkTaskSnapshotForDiagnostics.Operations.Any(item => item.Operation == operation))
                    throw new InvalidOperationException("Stop lost the outstanding producer cancellation or diagnostic.");
            }
        }
        finally
        {
            endpoint.Respond.TrySetResult();
            release.TrySetResult();
            log.Release.TrySetResult();
            await ((Task)pending.WaitAsync(ct)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task<int> InvokeAsync()
        {
            if (!duplex)
                return await proxy.UploadAsync(Input(), ct);
            var total = 0;
            await foreach (var value in proxy.DuplexAsync(Input(), ct).WithCancellation(ct))
                total += value;
            return total;
        }

        async IAsyncEnumerable<int> Input([EnumeratorCancellation] CancellationToken token = default)
        {
            producer = token;
            // This registration belongs to the RPC lifetime. Keep it after iterator disposal.
            _ = token.Register(() =>
            {
                entered.TrySetResult();
                release.Task.WaitAsync(ct).GetAwaiter().GetResult();
                throw log.Failure;
            });
            yield return 42;
            await Task.Yield();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EarlyDuplexOutputCompletesBeforeWriterExitAndLateFailureLeavesNextCallLive(bool reverse)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = new Endpoint();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IPeerUploadCompletion>(endpoint)
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IPeerUploadCompletion>(endpoint).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var direction = reverse ? pair.Reverse : pair.Forward;
        var table = direction.Client.PendingCalls;
        var proxy = reverse ? peer.GetProxy<IPeerUploadCompletion>() : client.GetProxy<IPeerUploadCompletion>();
        var cancelEntered = Signal();
        var releaseCallback = Signal();
        var failWriter = Signal();
        var writerExited = Signal();
        CancellationToken producer = default;
        Task<int>? next = null;
        var first = ReadAsync(HeldInput());
        try
        {
            await cancelEntered.Task.WaitAsync(ct);
            var handle = producer.WaitHandle.SafeWaitHandle;
            if (await first.WaitAsync(TimeSpan.FromSeconds(10), ct) != -1 ||
                writerExited.Task.IsCompleted || table.ActiveInputProducerCount != 1 || handle.IsClosed)
                throw new InvalidOperationException("Early output EOF did not leave the writer and callback under supervision.");

            // The old response reader is disposed and can be rented again. Hold
            // the next response until all failure handling for the old writer exits.
            next = ReadAsync(NextInput());
            await endpoint.Eof.Task.WaitAsync(ct);
            releaseCallback.TrySetResult();
            failWriter.TrySetResult();
            await writerExited.Task.WaitAsync(ct);
            while (!handle.IsClosed || table.ActiveInputProducerCount != 0)
                await Task.Delay(1, ct);
            if (next.IsCompleted || !table.Contains(direction.Server.LastAcceptedRequestId))
                throw new InvalidOperationException("A late input failure completed the next duplex call.");

            endpoint.Respond.TrySetResult();
            if (await next.WaitAsync(ct) != 42 || await proxy.PingAsync(ct) != 1)
                throw new InvalidOperationException("A late input failure corrupted the next response.");
            while (!direction.Clean)
                await Task.Delay(1, ct);
        }
        finally
        {
            endpoint.EarlyInput.TrySetResult();
            endpoint.Respond.TrySetResult();
            releaseCallback.TrySetResult();
            failWriter.TrySetResult();
            await ((Task)first.WaitAsync(ct)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (next is not null)
                await ((Task)next.WaitAsync(ct)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task<int> ReadAsync(IAsyncEnumerable<int> input)
        {
            var sum = 0;
            await foreach (var item in proxy.DuplexAsync(input, ct).WithCancellation(ct))
                sum += item;
            return sum;
        }

        async IAsyncEnumerable<int> HeldInput([EnumeratorCancellation] CancellationToken token = default)
        {
            producer = token;
            using var registration = token.Register(() =>
            {
                cancelEntered.TrySetResult();
                releaseCallback.Task.WaitAsync(ct).GetAwaiter().GetResult();
            });
            try
            {
                yield return -1;
                endpoint.EarlyInput.TrySetResult();
                await failWriter.Task.WaitAsync(ct);
                throw new InvalidOperationException("Late writer failure.");
            }
            finally { writerExited.TrySetResult(); }
        }

        static async IAsyncEnumerable<int> NextInput()
        {
            yield return 42;
            await Task.Yield();
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_client")]
    private static extern ref SharpLinkClient Owner(ClientConnection connection);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Endpoint : IPeerUploadCompletion
    {
        internal readonly TaskCompletionSource EarlyInput = Signal();
        internal readonly TaskCompletionSource Eof = Signal();
        internal readonly TaskCompletionSource Respond = Signal();

        public ValueTask<int> PingAsync(CancellationToken ct) => ValueTask.FromResult(1);

        public async ValueTask<int> UploadAsync(IAsyncEnumerable<int> input, CancellationToken ct)
        {
            var sum = 0;
            await foreach (var item in input.WithCancellation(ct))
            {
                if (item == -1)
                {
                    await EarlyInput.Task.WaitAsync(ct);
                    return item;
                }
                sum += item;
            }
            Eof.TrySetResult();
            await Respond.Task.WaitAsync(ct);
            return sum;
        }

        public async IAsyncEnumerable<int> DuplexAsync(IAsyncEnumerable<int> input,
            [EnumeratorCancellation] CancellationToken ct)
        {
            yield return await UploadAsync(input, ct);
        }
    }

    private sealed class BlockingLog(CancellationToken guard) : ILoggerFactory, ILogger
    {
        internal readonly Exception Failure = new InvalidOperationException("EOF producer callback fault");
        internal readonly TaskCompletionSource Entered = Signal();
        internal readonly TaskCompletionSource Release = Signal();

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is AggregateException error && error.Flatten().InnerExceptions.Contains(Failure))
            {
                Entered.TrySetResult();
                Release.Task.WaitAsync(guard).GetAwaiter().GetResult();
                throw new InvalidOperationException("Injected diagnostic fault.");
            }
        }
    }
}

[RpcContract]
public interface IPeerUploadCompletion : IService
{
    ValueTask<int> PingAsync(CancellationToken ct);
    ValueTask<int> UploadAsync(IAsyncEnumerable<int> input, CancellationToken ct);
    IAsyncEnumerable<int> DuplexAsync(IAsyncEnumerable<int> input, CancellationToken ct);
}
