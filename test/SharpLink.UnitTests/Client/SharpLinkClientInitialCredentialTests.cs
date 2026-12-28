using System.Linq;
using Microsoft.Extensions.Logging;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleReadinessDrainSupport;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientInitialCredentialTests
{
    private const string Marker = "synthetic-initial-provider-marker";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SharedConnectShouldRedactTheFirstDialInEitherProviderFailureOrder(bool secondFailsFirst)
    {
        var transport = new DialPair();
        var logger = new DialLogger();
        var entered = new[] { Signal(), Signal() };
        var release = new[] { Signal(), Signal() };
        Exception[] errors = [new IOException(Marker + "-first"), new TimeoutException(Marker + "-second")];
        var calls = 0;
        await using var client = Build(transport, logger, async ct =>
        {
            var index = Interlocked.Increment(ref calls) - 1;
            entered[index].TrySetResult();
            await release[index].Task.WaitAsync(ct);
            throw errors[index];
        });

        var direct = client.ConnectAsync().AsTask();
        var connections = new[] { Connection(), Connection() };
        // Admit the transports in dial order so each provider invocation has a known owner.
        for (var i = 0; i < connections.Length; i++)
        {
            transport.Dials[i].SetResult(connections[i]);
            await entered[i].Task.WaitAsync(Guard);
        }
        var joined = client.ConnectAsync().AsTask();
        await client.StartAsync();

        // Disposal starts after the provider exception has been recorded. This orders the
        // writes as well as the callbacks, including the case where dial 2 writes last.
        var first = secondFailsFirst ? 1 : 0;
        release[first].SetResult();
        await connections[first].DisposeStarted.Task.WaitAsync(Guard);
        Ensure(!direct.IsCompleted && !joined.IsCompleted, "both callers must wait for the other dial");
        release[1 - first].SetResult();
        await ExpectFailure(direct, errors[0]);
        await ExpectFailure(joined, errors[0]);
        var warning = await logger.First.Task.WaitAsync(Guard);
        await client.StopAsync();

        Ensure(transport.Count == 2 && calls == 2 && logger.Count == 1,
            "the two callers and the supervisor must share one pair of dials");
        Ensure(warning.Level == LogLevel.Warning && warning.Error is null &&
               warning.Fields.Count == 3 &&
               Equals(warning.Fields["ExceptionType"], nameof(IOException)) &&
               warning.Fields["FailureId"] is Guid id && id != Guid.Empty &&
               Equals(warning.Fields["{OriginalFormat}"],
                   "Client credential provider failed. Type={ExceptionType}, FailureId={FailureId}."),
            "the supervisor must redact the first dial's provider failure with its safe type");
        Ensure(!logger.Leaked, "neither provider's marker may reach a log message, field or exception");
    }

    [Test]
    public async Task SecondaryProviderFailureShouldNotRedactThePrimaryTransportError()
    {
        var transport = new DialPair();
        var logger = new DialLogger();
        var primary = new IOException("first transport failed");
        var second = Connection();
        var calls = 0;
        await using var client = Build(transport, logger, _ =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromException<ReadOnlyMemory<byte>>(new IOException(Marker));
        });

        var direct = client.ConnectAsync().AsTask();
        await client.StartAsync();
        transport.Dials[1].SetResult(second);
        await second.DisposeStarted.Task.WaitAsync(Guard);
        transport.Dials[0].SetException(primary);
        await ExpectFailure(direct, primary);
        var warning = await logger.First.Task.WaitAsync(Guard);
        await client.StopAsync();

        Ensure(transport.Count == 2 && calls == 1 && logger.Count == 1 && warning.Level == LogLevel.Warning &&
               ReferenceEquals(warning.Error, primary) && !warning.Fields.ContainsKey("FailureId"),
            "the selected transport failure must retain its ordinary warning and exception");
        Ensure(!logger.Leaked, "the secondary credential failure must stay out of transport logs");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static BlockingDisposeConnection Connection()
    {
        var connection = new BlockingDisposeConnection();
        connection.ReleaseDispose();
        return connection;
    }

    private static SharpLinkClient Build(DialPair transport, DialLogger logger,
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> provider)
        => ClientBuilderTestHelper.Build(transport, builder => builder
            .UseTimeProvider(new ManualTimeProvider())
            .UseLoggerFactory(logger)
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(provider))
            .UseConnectionPool(pool =>
            {
                pool.MinConnections = pool.MaxConnections = 2;
                pool.MaxConcurrentInitialConnections = 2;
            }));

    private static async Task ExpectFailure(Task connect, Exception expected)
    {
        try { await connect.WaitAsync(Guard); }
        catch (Exception error) when (ReferenceEquals(error, expected)) { return; }
        throw new InvalidOperationException("the gated connect unexpectedly succeeded");
    }

    private sealed class DialPair : IClientTransportFactory
    {
        internal readonly TaskCompletionSource<ITransportConnection>[] Dials =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously)
        ];
        internal int Count;

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => new(Dials[Interlocked.Increment(ref Count) - 1].Task.WaitAsync(cancellationToken));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed record Entry(LogLevel Level, Exception? Error, Dictionary<string, object?> Fields);

    private sealed class DialLogger : ILoggerFactory, ILogger
    {
        internal readonly TaskCompletionSource<Entry> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Count;
        internal volatile bool Leaked;

        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var fields = state as IEnumerable<KeyValuePair<string, object?>>;
            if (formatter(state, exception).Contains(Marker, StringComparison.Ordinal) ||
                exception?.ToString().Contains(Marker, StringComparison.Ordinal) == true ||
                fields?.Any(field => field.Value?.ToString()?.Contains(Marker, StringComparison.Ordinal) == true) == true)
                Leaked = true;
            if (eventId.Id != LogEvents.Client.ConnectionAttemptFailed)
                return;
            Interlocked.Increment(ref Count);
            First.TrySetResult(new Entry(logLevel, exception, fields?.ToDictionary(p => p.Key, p => p.Value) ?? []));
        }
    }
}
