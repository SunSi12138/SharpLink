using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleStartStopSupport;

namespace SharpLink.UnitTests.Client;

public sealed class ClientCredentialLogTests
{
    private const string Marker = "synthetic-provider-marker";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Test]
    public async Task SharedDialOnlyRedactsTheBackgroundObserver()
    {
        foreach (var topology in new[] { "fixed", "static", "dynamic", "loopback" })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var error = new IOException(Marker, new InvalidOperationException(Marker));
            var clock = new ManualTimeProvider();
            var logger = new Recorder();
            var transport = new SequenceClientTransportFactory();
            var count = 0;
            void Configure(SharpLinkClientBuilder builder)
            {
                builder.UseTimeProvider(clock);
                builder.UseLoggerFactory(logger);
                builder.UseAuthenticator(SharpLinkAuthenticator.CreateClient(async ct =>
                {
                    Interlocked.Increment(ref count);
                    entered.TrySetResult();
                    await release.Task.WaitAsync(ct);
                    throw error;
                }));
            }

            using var listener = topology == "loopback" ? new TcpListener(IPAddress.Loopback, 0) : null;
            listener?.Start();
            var endpoint = CreateEndpoint("only", 5001);
            await using var client = topology switch
            {
                "fixed" => ClientBuilderTestHelper.Build(transport, Configure),
                "loopback" => ClientBuilderTestHelper.Build(new SocketClientTransportFactory(listener!.LocalEndpoint), Configure),
                "static" => ClientBuilderTestHelper.BuildStatic(
                    [new StaticEndpointConfiguration(endpoint, transport)], Configure),
                _ => ClientBuilderTestHelper.BuildDynamic(
                    new FixedSnapshotResolver(new SharpLinkEndpointSnapshot(1, [endpoint])), _ => transport, Configure)
            };
            var direct = client.ConnectAsync().AsTask();
            await entered.Task.WaitAsync(Guard);
            using var peer = listener is null ? null : await listener.AcceptTcpClientAsync().WaitAsync(Guard);
            try { await client.StartAsync(); }
            finally { release.TrySetResult(); }
            var failure = await FailureOf(direct);
            Ensure(topology is "fixed" or "loopback" ? ReferenceEquals(error, failure) :
                ContainsException(failure, cause => ReferenceEquals(cause, error)),
                "explicit Connect must preserve the provider exception and the existing cluster wrappers");

            var warning = await logger.First.Task.WaitAsync(Guard);
            await client.StopAsync();
            Ensure(count == 1 && (listener is null ? transport.ConnectCount == 1 : !listener.Pending()),
                "one physical handshake expected");
            Ensure(logger.Count == 1 && warning.Level == LogLevel.Warning && warning.Error is null,
                "one warning without an Exception argument expected");
            Ensure(warning.Fields.Count == 3 &&
                warning.Fields.TryGetValue("ExceptionType", out var kind) && Equals(kind, nameof(IOException)) &&
                warning.Fields.TryGetValue("FailureId", out var id) && id is Guid guid && guid != Guid.Empty &&
                warning.Fields.TryGetValue("{OriginalFormat}", out var format) &&
                Equals(format, "Client credential provider failed. Type={ExceptionType}, FailureId={FailureId}."),
                "only a fixed template, safe classification and correlation ID are allowed");
            Ensure(!warning.Message.Contains(Marker, StringComparison.Ordinal) &&
                warning.Fields.All(field => field.Value?.ToString()?.Contains(Marker, StringComparison.Ordinal) != true),
                "no provider text in rendered or structured logs");
        }
    }

    [Test]
    public async Task ShutdownAndHandshakeTimeoutAreNotProviderFailures()
    {
        foreach (var stop in new[] { false, true })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new ManualTimeProvider();
            var logger = new Recorder();
            var transport = new SequenceClientTransportFactory();
            await using var client = ClientBuilderTestHelper.Build(transport, builder =>
            {
                builder.UseTimeProvider(clock);
                builder.UseLoggerFactory(logger);
                builder.UseProtocol(options => options.HandshakeTimeout = TimeSpan.FromSeconds(1));
                builder.UseAuthenticator(SharpLinkAuthenticator.CreateClient(async ct =>
                {
                    entered.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                    finally { drained.TrySetResult(); }
                    return ReadOnlyMemory<byte>.Empty;
                }));
            });
            await client.StartAsync();
            await entered.Task.WaitAsync(Guard);
            var direct = client.ConnectAsync().AsTask();
            var shutdown = client.WaitForShutdownAsync();
            Ensure(!direct.IsCompleted && !shutdown.IsCompleted, "both observers must join the active dial");
            if (stop)
                await client.StopAsync().AsTask().WaitAsync(Guard);
            else
                clock.Advance(TimeSpan.FromSeconds(1));
            await drained.Task.WaitAsync(Guard);
            var failure = await FailureOf(direct);
            if (!stop)
            {
                var warning = await logger.First.Task.WaitAsync(Guard);
                Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.Unavailable } &&
                    ReferenceEquals(warning.Error, failure), "timeout retains the existing public error and log");
                await client.StopAsync();
            }
            await shutdown.WaitAsync(Guard);
            var snapshot = client.FrameworkTaskSnapshotForDiagnostics;
            Ensure(snapshot.IsSealed && snapshot.IsDrained && snapshot.ActiveTasks == 0 &&
                snapshot.ExternallyObservedTasks == 0 && snapshot.RetainedFailures == 0,
                "shutdown must drain the supervisor and its shared initial dial without a retained failure");
            Ensure(client.LifecycleState == SharpLinkClientLifecycleState.Stopped &&
                client.ReadyConnectionCount == 0 && transport.ConnectCount == 1 && clock.ActiveTimerCount == 0,
                "the fixed client must finish with one dial, no published connection and no armed timer");
            Ensure(!logger.ProviderWarning, "cancellation or timeout must not be reported as provider failure");
        }
    }

    private static async Task<Exception> FailureOf(Task attempt)
    {
        try { await attempt.WaitAsync(Guard); }
        catch (Exception error) when (attempt.IsCompleted) { return error; }
        throw new InvalidOperationException("the gated initial connect unexpectedly succeeded");
    }

    private sealed record Entry(LogLevel Level, string Message, Exception? Error, Dictionary<string, object?> Fields);

    private sealed class Recorder : ILoggerFactory, ILogger
    {
        internal readonly TaskCompletionSource<Entry> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Count;
        internal volatile bool ProviderWarning;

        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id != LogEvents.Client.ConnectionAttemptFailed)
                return;
            var fields = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.ToDictionary(pair => pair.Key, pair => pair.Value) : new Dictionary<string, object?>();
            if (fields.ContainsKey("FailureId"))
                ProviderWarning = true;
            Interlocked.Increment(ref Count);
            First.TrySetResult(new Entry(logLevel, formatter(state, exception), exception, fields));
        }
    }
}
