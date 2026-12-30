using Microsoft.Extensions.Logging;

namespace SharpLink.IntegrationTests;

public sealed class PeerUploadCancellationReentryTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectedUploadAllowsSynchronousPingFromProducerCancellation(bool reverse)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var suspended = Signal();
        using var listenerLog = new CallbackLog();
        using var dialerLog = new CallbackLog();
        var log = reverse ? listenerLog : dialerLog;
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseLoggerFactory(listenerLog)
            .AddService<IPeerUploadSignal>(new Endpoint(1, suspended.Task))
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseLoggerFactory(dialerLog).UseRequestTimeout()
            .AddService<IPeerUploadSignal>(new Endpoint(2, suspended.Task)).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var toHub = client.GetProxy<IPeerUploadSignal>();
        var toWorker = peer.GetProxy<IPeerUploadSignal>();
        var proxy = reverse ? toWorker : toHub;
        var table = (reverse ? pair.Reverse : pair.Forward).Client.PendingCalls;
        var resume = Signal();
        var producerExited = Signal();
        var reply = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = Signal();
        CancellationToken producer = default;
        await CheckBothDirections();
        var pending = proxy.UploadAsync(Input(), ct).AsTask();
        try
        {
            if (await reply.Task.WaitAsync(ct) != (reverse ? 2 : 1))
                throw new InvalidOperationException("The nested Ping reached the wrong service.");
            await producerExited.Task.WaitAsync(ct);
            if (!producer.IsCancellationRequested)
                throw new InvalidOperationException("The callback did not observe producer cancellation.");
            var handle = producer.WaitHandle.SafeWaitHandle;
            await CheckBothDirections().WaitAsync(TimeSpan.FromSeconds(10), ct);
            if ((await client.CheckHealthAsync(ct)).Outcome != SharpLinkHealthProbeOutcome.Success ||
                table.ActiveInputProducerCount != 1 || handle.IsClosed)
                throw new InvalidOperationException("The held callback lost its producer or blocked the physical reader.");
            release.TrySetResult();
            try
            {
                await pending.WaitAsync(ct);
                throw new InvalidOperationException("A rejected upload returned a result.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.InvalidArgument) { }
            while (!pair.Forward.Clean || !pair.Reverse.Clean || !handle.IsClosed)
                await Task.Delay(1, ct);
            await log.Reported.Task.WaitAsync(ct);
            await CheckBothDirections();
            if (peer.State != PeerSessionState.Active || server.Peers.ActiveSessionCount != 1)
                throw new InvalidOperationException("The original peer connection was lost.");
        }
        finally
        {
            release.TrySetResult();
            resume.TrySetResult();
            await ((Task)pending.WaitAsync(ct)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task CheckBothDirections()
        {
            if (await toHub.PingAsync(ct) != 1 || await toWorker.PingAsync(ct) != 2)
                throw new InvalidOperationException("A side call returned the wrong identity.");
        }

        async IAsyncEnumerable<int> Input([EnumeratorCancellation] CancellationToken token = default)
        {
            producer = token;
            var registration = token.Register(OnCancel);
            try
            {
                yield return 1;
                suspended.TrySetResult();
                await resume.Task.WaitAsync(ct);
            }
            finally
            {
                // Exit even while the callback still holds the cancellation source.
                registration.Unregister();
                producerExited.TrySetResult();
            }
        }

        void OnCancel()
        {
            resume.TrySetResult();
            try
            {
                var value = proxy.PingAsync(CancellationToken.None).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(10), ct).GetAwaiter().GetResult();
                reply.TrySetResult(value);
                release.Task.WaitAsync(ct).GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                reply.TrySetException(error);
                throw;
            }
            throw log.Failure;
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Endpoint(int id, Task suspended) : IPeerUploadSignal
    {
        public ValueTask<int> PingAsync(CancellationToken ct) => ValueTask.FromResult(id);

        public async ValueTask<int> UploadAsync(IAsyncEnumerable<int> input, CancellationToken ct)
        {
            await foreach (var item in input.WithCancellation(ct))
            {
                await suspended.WaitAsync(ct);
                throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, $"Rejected {item}.");
            }
            throw new InvalidOperationException("Missing upload.");
        }
    }

    private sealed class CallbackLog : ILoggerFactory, ILogger
    {
        internal readonly Exception Failure = new InvalidOperationException("Producer callback failed.");
        internal readonly TaskCompletionSource Reported = Signal();

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is AggregateException failure && failure.Flatten().InnerExceptions.Contains(Failure))
            {
                Reported.TrySetResult();
                throw new InvalidOperationException("Diagnostic failure.");
            }
        }
    }
}

[RpcContract]
public interface IPeerUploadSignal : IService
{
    ValueTask<int> PingAsync(CancellationToken ct);
    ValueTask<int> UploadAsync(IAsyncEnumerable<int> input, CancellationToken ct);
}
