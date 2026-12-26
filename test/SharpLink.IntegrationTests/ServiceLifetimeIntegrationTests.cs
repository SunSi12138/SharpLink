using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Reflection;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class ServiceLifetimeIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task ServerStopShouldJoinConnectionServiceCleanup()
    {
        BlockingConnectionCleanupProbe.Reset();
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync();
        var service = await client.PrepareTestServiceAsync<IBlockingConnectionCleanupProbe>();
        _ = await service.ActivateAsync();

        var stop = server.StopAsync(TimeSpan.FromSeconds(2)).AsTask();
        await BlockingConnectionCleanupProbe.DisposeStarted.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            await Task.Delay(50);
            Ensure(!stop.IsCompleted,
                "Server Stop must not complete while an owned connection service is still disposing");
        }
        finally
        {
            BlockingConnectionCleanupProbe.ReleaseDispose();
        }

        await stop.WaitAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
        Ensure(BlockingConnectionCleanupProbe.DisposeCount == 1,
            "connection service cleanup must complete exactly once before Stop returns");
    }

    [Test]
    public async Task ConnectionLifetimeShouldReusePerConnectionAndDisposeOnDisconnect()
    {
        ConnectionLifetimeProbe.Reset();
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var firstClient = CreateClient(port);
        await using var secondClient = CreateClient(port);
        await firstClient.ConnectAsync();
        await secondClient.ConnectAsync();

        var first = await firstClient.PrepareTestServiceAsync<IConnectionLifetimeProbe>();
        var second = await secondClient.PrepareTestServiceAsync<IConnectionLifetimeProbe>();
        Ensure(ConnectionLifetimeProbe.Created == 0, "preparing a contract must not activate a connection service");
        var firstId = await first.GetInstanceIdAsync();
        Ensure(await first.GetInstanceIdAsync() == firstId, "one instance is reused on a connection");
        var secondId = await second.GetInstanceIdAsync();
        Ensure(secondId != firstId, "different physical connections receive different instances");
        Ensure(ConnectionLifetimeProbe.Created == 2, "two connection instances created");

        await firstClient.StopAsync();
        await WaitUntilAsync(() => ConnectionLifetimeProbe.Disposed == 1);
        Ensure(await second.GetInstanceIdAsync() == secondId, "other connection remains usable");

        await secondClient.StopAsync();
        await WaitUntilAsync(() => ConnectionLifetimeProbe.Disposed == 2);
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    [Test]
    public async Task CallLifetimeShouldCreateOneInstancePerUnaryOrWholeStream()
    {
        CallLifetimeProbe.Reset();
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync();
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        Ensure(CallLifetimeProbe.Created == 0, "preparing a contract must not activate a call service");

        var first = await service.GetInstanceIdAsync();
        var second = await service.GetInstanceIdAsync();
        Ensure(first != second, "unary calls receive independent instances");
        Ensure(CallLifetimeProbe.Created == 2 && CallLifetimeProbe.Disposed == 2,
            "unary call scopes end with each invocation");

        var stream = service.StreamInstanceIdAsync().GetAsyncEnumerator();
        try
        {
            Ensure(await stream.MoveNextAsync(), "stream first item");
            var streamId = stream.Current;
            Ensure(CallLifetimeProbe.Created == 3 && CallLifetimeProbe.Disposed == 2,
                "stream instance remains alive while server enumeration is active");
            CallLifetimeProbe.ReleaseStream();
            Ensure(await stream.MoveNextAsync() && stream.Current == streamId,
                "whole stream uses one service instance");
            Ensure(!await stream.MoveNextAsync(), "stream completes");
        }
        finally
        {
            CallLifetimeProbe.ReleaseStream();
            await stream.DisposeAsync();
        }
        await WaitUntilAsync(() => CallLifetimeProbe.Disposed == 3);

        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false, false, false)]
    [Arguments(false, false, true, false)]
    [Arguments(true, false, true, false)]
    [Arguments(false, true, false, false)]
    [Arguments(false, false, false, true)]
    [Arguments(false, true, false, true)]
    public async Task CallLifetimeShouldJoinPendingHandlerAndDisposalBeforeResponse(
        bool fault, bool disconnect, bool timed, bool synchronousHandler)
    {
        CallLifetimeProbe.Reset();
        var tail = CallLifetimeProbe.ArmTail(fault, synchronousHandler);
        var mapper = new LeaseTailExceptionMapper();
        using var log = new LeaseTailScopeLogger();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseExceptionMapper(mapper)
            .UseLoggerFactory(log)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port, timed);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var invocation = service.GetGatedInstanceIdAsync().AsTask();
        long requestId;
        SharpLinkCallContextSnapshot handler;
        Task? close = null;
        try
        {
            handler = await tail.HandlerEntered.Task.WaitAsync(guard.Token);
            var deadline = typeof(SharpLinkCallContextSnapshot)
                .GetProperty("LocalRpcDeadline", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var hasDeadline = deadline.PropertyType.GetProperty("HasValue", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Ensure((bool)hasDeadline.GetValue(deadline.GetValue(handler))! == timed,
                "the server must see the selected deadline shape");
            requestId = connection.LastAcceptedRequestId;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                pending.HasReadyInvocationForDiagnostics);
            Ensure(!invocation.IsCompleted && tail.DisposalEntered.Task.IsCompleted == synchronousHandler,
                "only a completed handler can start cleanup before the handler gate opens");

            if (disconnect)
            {
                close = connection.CloseAsync().AsTask();
                await WaitUntilAsync(() => connection.ConnectionToken.IsCancellationRequested);
            }
            tail.ReleaseHandler.TrySetResult();
            var disposal = await tail.DisposalEntered.Task.WaitAsync(guard.Token);
            Ensure(ReferenceEquals(handler, disposal), "cleanup runs in the original call context");
            Ensure(CallLifetimeProbe.Disposed == 0 && connection.ActiveCalls == 1 &&
                connection.PreparedBindings.Snapshot().Users == 1,
                "the original capacity and binding stay owned through asynchronous cleanup, even on disconnect");

            if (!disconnect)
            {
                Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 2 &&
                    CallLifetimeProbe.Disposed == 1 && !invocation.IsCompleted,
                    "a sibling on the same session has an independent service and scope");
            }
        }
        finally
        {
            tail.ReleaseHandler.TrySetResult();
            tail.ReleaseDisposal.TrySetResult();
        }

        if (disconnect)
        {
            await close!.WaitAsync(guard.Token);
            try { _ = await invocation.WaitAsync(guard.Token); }
            catch (Exception) when (invocation.IsFaulted || invocation.IsCanceled) { }
            Ensure(invocation.IsFaulted || invocation.IsCanceled, "disconnect does not publish success");
        }
        else
        {
            try
            {
                Ensure(await invocation.WaitAsync(guard.Token) == 1 && !fault,
                    "the original result is published after cleanup");
            }
            catch (SharpLinkException exception) when (fault)
            {
                Ensure(exception.Code == SharpLinkErrorCode.FailedPrecondition, "the lease failure was mapped");
                var mapped = await mapper.Observed.Task.WaitAsync(guard.Token);
                Ensure(mapped.Context.RequestId == requestId && mapped.Context.Call.Equals(handler.Call) && mapped.Error is AggregateException aggregate &&
                    aggregate.InnerExceptions is [{ Message: "gated handler failed" }, { Message: "gated disposal failed" }],
                    "failure mapping sees the original context and handler-then-cleanup error order");
            }

            Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 3 &&
                CallLifetimeProbe.Created == 3 && CallLifetimeProbe.Disposed == 3,
                "each invocation disposes exactly once and the same session recovers");
        }

        await log.ScopeExited(requestId).WaitAsync(guard.Token);
        await WaitUntilAsync(() => server.ActiveCallCountForDiagnostics == 0 && connection.ActiveCalls == 0 &&
            connection.PreparedBindings.Snapshot().Users == 0 && !connection.CallCancellations.TryGetValue(requestId, out _));
        if (disconnect)
            Ensure(CallLifetimeProbe.Disposed == 1, "the disconnected call disposes once after physical drain");
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    [Test]
    [NotInParallel]
    public async Task ServerDeadlineShouldWinWhileOnlyCallScopeDisposalIsPending()
    {
        CallLifetimeProbe.Reset();
        var tail = CallLifetimeProbe.ArmTail(fault: false, synchronousHandler: true);
        var serverClock = new ManualTimeProvider();
        var clientClock = new ManualTimeProvider();
        var timeout = TimeSpan.FromSeconds(2);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var shutdown = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseTimeProvider(serverClock)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var serverTask = server.RunUntilStoppedAsync(shutdown.Token).AsTask();
        await using var client = SharpClientBuilder.Create()
            .UseTimeProvider(clientClock)
            .UseRequestTimeout(timeout)
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .Build();
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var invocation = service.GetGatedInstanceIdAsync().AsTask();
        long requestId;
        try
        {
            var handler = await tail.HandlerEntered.Task.WaitAsync(guard.Token);
            var cleanup = await tail.DisposalEntered.Task.WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            Ensure(ReferenceEquals(handler, cleanup) && !tail.ReleaseHandler.Task.IsCompleted,
                "the handler has already returned synchronously, with only disposal still pending");
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var call) &&
                call.HasReadyInvocationForDiagnostics);
            serverClock.Advance(timeout);
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var call) &&
                call.Reason == ServerCallCancellationReason.DeadlineExceeded);
            Ensure(!invocation.IsCompletedSuccessfully && CallLifetimeProbe.Disposed == 0 &&
                server.ActiveCallCountForDiagnostics == 1 && connection.ActiveCalls == 1 &&
                connection.PreparedBindings.Snapshot().Users == 1,
                "actual server expiry cannot return the binding, permit or scope while disposal awaits");
        }
        finally
        {
            tail.ReleaseDisposal.TrySetResult();
        }
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && server.ActiveCallCountForDiagnostics == 0 &&
            connection.PreparedBindings.Snapshot().Users == 0 && !connection.CallCancellations.TryGetValue(requestId, out _));
        Ensure(CallLifetimeProbe.Disposed == 1, "the expired call's scope is disposed exactly once");

        // A later response on the same ordered TCP session would follow any erroneous late success.
        Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 2 &&
            !invocation.IsCompletedSuccessfully, "no success escapes after the expired call's disposal");
        clientClock.Advance(timeout);
        try
        {
            _ = await invocation.WaitAsync(guard.Token);
            Ensure(false, "the expired call must not return a result");
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.DeadlineExceeded)
        {
        }
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await shutdown.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    private sealed class LeaseTailExceptionMapper : IRpcExceptionMapper
    {
        internal TaskCompletionSource<(Exception Error, SharpLinkServerInvocationContext Context)> Observed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SharpLinkException Map(Exception error, SharpLinkServerInvocationContext context)
        {
            Observed.TrySetResult((error, context));
            return new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "lease tail failed");
        }
    }

    private sealed class LeaseTailScopeLogger : ILoggerFactory, ILogger
    {
        private readonly ConcurrentDictionary<long, TaskCompletionSource> _scopes = new();

        internal Task ScopeExited(long requestId) => Signal(requestId).Task;

        private TaskCompletionSource Signal(long requestId)
            => _scopes.GetOrAdd(requestId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Dispose() { }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                foreach (var value in values)
                    if (value is { Key: "RequestId", Value: long requestId })
                        return new RequestScope(Signal(requestId));
            }
            return null;
        }

        private sealed class RequestScope(TaskCompletionSource signal) : IDisposable
        {
            public void Dispose() => signal.SetResult();
        }
    }

    [Test]
    [NotInParallel]
    public async Task AdmissionRejectionShouldNotCreateCallLifetimeService()
    {
        CallLifetimeProbe.Reset();
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseAdmissionControl(options =>
                options.AddContract<ICallLifetimeProbe>(rule => rule.UseConcurrency(1)))
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync();
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        Ensure(CallLifetimeProbe.Created == 0, "preparing a contract must not activate a call service");
        var program = ((SharpLinkServer)server).CurrentAdmissionProgramForTests
            ?? throw new InvalidOperationException("the configured admission program must be active");

        await using var stream = service.StreamInstanceIdAsync().GetAsyncEnumerator();
        Ensure(await stream.MoveNextAsync(), "admitted call-lifetime stream");
        Ensure(CallLifetimeProbe.Created == 1 && CallLifetimeProbe.Disposed == 0,
            "one active call instance");
        try
        {
            _ = await service.GetInstanceIdAsync();
            throw new Exception("assert failed: call-lifetime overload should be rejected");
        }
        catch (SharpLinkException exception)
        {
            Ensure(exception.Code == SharpLinkErrorCode.ResourceExhausted,
                "call-lifetime overload status");
        }
        Ensure(CallLifetimeProbe.Created == 1,
            "rejected call must not construct a call-lifetime instance");

        CallLifetimeProbe.ReleaseStream();
        Ensure(await stream.MoveNextAsync(), "active stream resumes");
        Ensure(!await stream.MoveNextAsync(), "active stream completes");
        await WaitUntilAsync(() => CallLifetimeProbe.Disposed == 1 && program.ActiveUses == 0);
        _ = await service.GetInstanceIdAsync();
        Ensure(CallLifetimeProbe.Created == 2 && CallLifetimeProbe.Disposed == 2,
            "new call admitted and disposed after recovery");

        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    [Test]
    public async Task BuilderFiltersShouldBeValidatedAndIsolatedPerServer()
    {
        using var firstCancellation = new CancellationTokenSource();
        var firstBuilder = SharpLinkServerBuilder.Create()
            .DisableAutomaticServiceRegistration()
            .EnableService<ICallLifetimeProbe>()
            .ExcludeService<IMissingLifetimeProbe>()
            .UseTcp(0, IPAddress.Loopback);
        var firstPort = ((IPEndPoint)firstBuilder.Transport!.LocalEndPoint!).Port;
        await using var firstServer = firstBuilder.Build();
        var firstServerTask = firstServer.RunUntilStoppedAsync(firstCancellation.Token).AsTask();
        await using var firstClient = CreateClient(firstPort);
        await firstClient.ConnectAsync();
        var enabled = await firstClient.PrepareTestServiceAsync<ICallLifetimeProbe>();
        _ = await enabled.GetInstanceIdAsync();
        var filtered = firstClient.CreateProxy<IConnectionLifetimeProbe>();
        try
        {
            await filtered.PrepareAsync(TimeSpan.FromSeconds(5));
            throw new Exception("assert failed: disabled automatic registration must hide non-enabled services");
        }
        catch (SharpLinkException exception)
        {
            Ensure(exception.Code == SharpLinkErrorCode.FailedPrecondition,
                "filtered service contract acquisition");
        }
        await firstClient.StopAsync();
        await firstServer.StopAsync(TimeSpan.FromSeconds(2));
        await firstCancellation.CancelAsync();
        await IgnoreStopAsync(firstServerTask);

        using var secondCancellation = new CancellationTokenSource();
        var secondBuilder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback);
        var secondPort = ((IPEndPoint)secondBuilder.Transport!.LocalEndPoint!).Port;
        await using var secondServer = secondBuilder.Build();
        var secondServerTask = secondServer.RunUntilStoppedAsync(secondCancellation.Token).AsTask();
        await using var secondClient = CreateClient(secondPort);
        await secondClient.ConnectAsync();
        var service = await secondClient.PrepareTestServiceAsync<IConnectionLifetimeProbe>();
        _ = await service.GetInstanceIdAsync();
        await secondClient.StopAsync();
        await secondServer.StopAsync(TimeSpan.FromSeconds(2));
        await secondCancellation.CancelAsync();
        await IgnoreStopAsync(secondServerTask);

        var missingBuilder = SharpLinkServerBuilder.Create()
            .DisableAutomaticServiceRegistration()
            .EnableService<IMissingLifetimeProbe>()
            .UseTcp(0, IPAddress.Loopback);
        try
        {
            _ = missingBuilder.Build();
            throw new Exception("assert failed: enabling a missing generated service must fail Build");
        }
        catch (InvalidOperationException exception)
        {
            Ensure(exception.Message.Contains(typeof(IMissingLifetimeProbe).FullName!, StringComparison.Ordinal),
                "missing enabled service diagnostic");
        }
        Ensure(missingBuilder.Transport is null,
            "failed Build must consume and release its listener");
    }

    private static ISharpLinkClient CreateClient(int port, bool timed = false)
    {
        var builder = SharpClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        return (timed ? builder.UseRequestTimeout() : builder.DisableRequestTimeout()).Build();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 3d);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() >= deadline)
                throw new TimeoutException("Lifetime condition was not reached.");
            await Task.Delay(10);
        }
    }

    private static async Task IgnoreStopAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
        {
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"assert failed: {message}");
    }
}

[RpcContract]
public interface IMissingLifetimeProbe : IService
{
    [NonCancellable]
    ValueTask<int> MissingAsync();
}

[RpcContract]
public interface IConnectionLifetimeProbe : IService
{
    [NonCancellable]
    ValueTask<int> GetInstanceIdAsync();
}

[RpcContract]
public interface IBlockingConnectionCleanupProbe : IService
{
    [NonCancellable]
    ValueTask<int> ActivateAsync();
}

[RpcService(Lifetime = SharpLinkServiceLifetime.Connection)]
public sealed class BlockingConnectionCleanupProbe : IBlockingConnectionCleanupProbe, IAsyncDisposable
{
    private static TaskCompletionSource _disposeStarted = NewSignal();
    private static TaskCompletionSource _disposeRelease = NewSignal();
    private static int _disposeCount;

    internal static Task DisposeStarted => Volatile.Read(ref _disposeStarted).Task;
    internal static int DisposeCount => Volatile.Read(ref _disposeCount);

    internal static void Reset()
    {
        Volatile.Write(ref _disposeStarted, NewSignal());
        Volatile.Write(ref _disposeRelease, NewSignal());
        Volatile.Write(ref _disposeCount, 0);
    }

    internal static void ReleaseDispose() => Volatile.Read(ref _disposeRelease).TrySetResult();

    public ValueTask<int> ActivateAsync() => ValueTask.FromResult(1);

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        Volatile.Read(ref _disposeStarted).TrySetResult();
        await Volatile.Read(ref _disposeRelease).Task.ConfigureAwait(false);
    }

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[RpcService(Lifetime = SharpLinkServiceLifetime.Connection)]
public sealed class ConnectionLifetimeProbe : IConnectionLifetimeProbe, IAsyncDisposable
{
    private static int _nextId;
    private static int _created;
    private static int _disposed;
    private readonly int _id;

    public ConnectionLifetimeProbe()
    {
        _id = Interlocked.Increment(ref _nextId);
        Interlocked.Increment(ref _created);
    }

    internal static int Created => Volatile.Read(ref _created);
    internal static int Disposed => Volatile.Read(ref _disposed);

    internal static void Reset()
    {
        Volatile.Write(ref _nextId, 0);
        Volatile.Write(ref _created, 0);
        Volatile.Write(ref _disposed, 0);
    }

    public ValueTask<int> GetInstanceIdAsync() => ValueTask.FromResult(_id);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposed);
        return ValueTask.CompletedTask;
    }
}

[RpcContract]
public interface ICallLifetimeProbe : IService
{
    [NonCancellable]
    ValueTask<int> GetInstanceIdAsync();

    [NonCancellable]
    ValueTask<int> GetGatedInstanceIdAsync(SharpLinkCallContextSnapshot? context = null);

    ValueTask<int> GetCooperativeGatedInstanceIdAsync(CancellationToken token, SharpLinkCallContextSnapshot? context = null);

    ValueTask AcknowledgeAsync(CancellationToken token = default, SharpLinkCallContextSnapshot? context = null);

    [NonCancellable]
    IAsyncEnumerable<int> StreamInstanceIdAsync();
}

[RpcService(Lifetime = SharpLinkServiceLifetime.Call)]
public sealed class CallLifetimeProbe : ICallLifetimeProbe, IAsyncDisposable
{
    private static TaskCompletionSource _streamRelease = NewSignal();
    private static LeaseTail? _armedTail;
    private static int _nextId;
    private static int _created;
    private static int _disposed;
    private readonly int _id;
    private LeaseTail? _tail;

    public CallLifetimeProbe()
    {
        _id = Interlocked.Increment(ref _nextId);
        Interlocked.Increment(ref _created);
    }

    internal static int Created => Volatile.Read(ref _created);
    internal static int Disposed => Volatile.Read(ref _disposed);

    internal static void Reset()
    {
        Volatile.Write(ref _streamRelease, NewSignal());
        Volatile.Write(ref _armedTail, null);
        Volatile.Write(ref _nextId, 0);
        Volatile.Write(ref _created, 0);
        Volatile.Write(ref _disposed, 0);
    }

    internal static void ReleaseStream() => Volatile.Read(ref _streamRelease).TrySetResult();

    internal static LeaseTail ArmTail(bool fault, bool synchronousHandler = false)
    {
        var tail = new LeaseTail(fault, synchronousHandler);
        Volatile.Write(ref _armedTail, tail);
        return tail;
    }

    public ValueTask<int> GetInstanceIdAsync() => ValueTask.FromResult(_id);

    public ValueTask<int> GetGatedInstanceIdAsync(SharpLinkCallContextSnapshot? context = null) => RunGatedAsync(default, context);

    public ValueTask<int> GetCooperativeGatedInstanceIdAsync(CancellationToken token, SharpLinkCallContextSnapshot? context = null) => RunGatedAsync(token, context);

    public async ValueTask AcknowledgeAsync(CancellationToken token = default, SharpLinkCallContextSnapshot? context = null)
        => _ = await RunGatedAsync(token, context, failInHandler: false).ConfigureAwait(false);

    private async ValueTask<int> RunGatedAsync(CancellationToken token, SharpLinkCallContextSnapshot? supplied, bool failInHandler = true)
    {
        var tail = _tail = Interlocked.Exchange(ref _armedTail, null)
            ?? throw new InvalidOperationException("No gated call was requested.");
        var context = tail.Context = supplied ?? throw new InvalidOperationException("No explicit call context.");
        tail.HandlerToken = token;
        tail.HandlerEntered.TrySetResult(context);
        if (!tail.SynchronousHandler)
            await tail.ReleaseHandler.Task.ConfigureAwait(false);
        if (!ReferenceEquals(context, tail.Context))
            throw new InvalidOperationException("The handler lost its call context.");
        if (failInHandler && tail.Fault)
            throw new InvalidOperationException("gated handler failed");
        return _id;
    }

    public async IAsyncEnumerable<int> StreamInstanceIdAsync()
    {
        yield return _id;
        await Volatile.Read(ref _streamRelease).Task.ConfigureAwait(false);
        yield return _id;
    }

    public ValueTask DisposeAsync()
    {
        if (_tail is { } tail)
            return DisposeGatedAsync(tail);
        Interlocked.Increment(ref _disposed);
        return ValueTask.CompletedTask;
    }

    private static async ValueTask DisposeGatedAsync(LeaseTail tail)
    {
        var context = tail.Context ?? throw new InvalidOperationException("No cleanup call context.");
        tail.DisposalEntered.TrySetResult(context);
        await tail.ReleaseDisposal.Task.ConfigureAwait(false);
        if (!ReferenceEquals(context, tail.Context))
            throw new InvalidOperationException("Cleanup lost its call context.");
        Interlocked.Increment(ref _disposed);
        if (tail.Fault)
            throw new InvalidOperationException("gated disposal failed");
    }

    internal sealed class LeaseTail(bool fault, bool synchronousHandler)
    {
        internal bool Fault { get; } = fault;
        internal bool SynchronousHandler { get; } = synchronousHandler;
        internal SharpLinkCallContextSnapshot? Context { get; set; }
        internal CancellationToken HandlerToken { get; set; }
        internal TaskCompletionSource<SharpLinkCallContextSnapshot> HandlerEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<SharpLinkCallContextSnapshot> DisposalEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseHandler { get; } = NewSignal();
        internal TaskCompletionSource ReleaseDisposal { get; } = NewSignal();
    }

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
