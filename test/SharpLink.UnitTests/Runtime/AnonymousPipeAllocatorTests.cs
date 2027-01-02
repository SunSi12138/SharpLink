using System.IO.Pipelines;
using System.IO.Pipes;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;

namespace SharpLink.UnitTests.Runtime;

public class AnonymousPipeAllocatorTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LocalClientShouldShareSafeHandlesAndAllowEitherPeerToDisposeFirst(bool serverFirst)
    {
        await using var listener = new AnonymousPipeServerTransportListener(1);
        var offer = await listener.AllocateAsync();
        await using var server = await listener.AcceptAsync();
        await using var factory = offer.CreateLocalClientTransportFactory();
        offer.CompleteHandleTransfer();
        offer.Dispose();
        await using var client = await factory.ConnectAsync();
        var serverInput = (AnonymousPipeServerStream)GetStream(server, "_inputStream");
        var serverOutput = (AnonymousPipeServerStream)GetStream(server, "_outputStream");
        var clientInput = (AnonymousPipeClientStream)GetStream(client, "_inputStream");
        var clientOutput = (AnonymousPipeClientStream)GetStream(client, "_outputStream");
        var inputHandle = serverOutput.ClientSafePipeHandle;
        var outputHandle = serverInput.ClientSafePipeHandle;

        Ensure(ReferenceEquals(inputHandle, clientInput.SafePipeHandle) &&
               ReferenceEquals(outputHandle, clientOutput.SafePipeHandle),
            "local peers must share the same safe-handle objects, preventing duplicate native closes");
        Ensure(!inputHandle.IsClosed && !outputHandle.IsClosed,
            "completing or disposing a locally consumed offer must preserve both client handles");
        await ExpectException<InvalidOperationException>(factory.ConnectAsync().AsTask());

        await factory.DisposeAsync();
        Ensure(!inputHandle.IsClosed && !outputHandle.IsClosed,
            "disposing the consumed factory must leave an established connection usable");
        await (serverFirst ? server : client).DisposeAsync();
        Ensure(inputHandle.IsClosed && outputHandle.IsClosed,
            "the first peer's disposal must close both shared client handles");
        await (serverFirst ? client : server).DisposeAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DisposingAnUnusedLocalFactoryReleasesBothHandlesAndSignalsEof(bool preCancelled)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var listener = new AnonymousPipeServerTransportListener(1);
        var offer = await listener.AllocateAsync();
        await using var server = await listener.AcceptAsync();
        var input = (AnonymousPipeServerStream)GetStream(server, "_inputStream");
        var output = (AnonymousPipeServerStream)GetStream(server, "_outputStream");
        await using var factory = offer.CreateLocalClientTransportFactory();
        offer.Dispose();
        if (preCancelled)
            await ExpectException<OperationCanceledException>(factory.ConnectAsync(new CancellationToken(true)).AsTask());

        await factory.DisposeAsync();
        await factory.DisposeAsync();
        Ensure(input.ClientSafePipeHandle.IsClosed && output.ClientSafePipeHandle.IsClosed,
            "abandoning the local factory must close its unclaimed client handles");
        var result = await server.Input.ReadAsync(timeout.Token);
        Ensure(!result.IsCanceled && result.IsCompleted && result.Buffer.IsEmpty, "the peer did not observe EOF");
        server.Input.AdvanceTo(result.Buffer.End);
        await ExpectException<ObjectDisposedException>(factory.ConnectAsync().AsTask());
    }

    [Test]
    public async Task LocalFactoryDisposalCanRaceConnectionButCannotRevokeAHandedOffPair()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var listener = new AnonymousPipeServerTransportListener(1);
        for (var i = 0; i < 32; i++)
        {
            using var offer = await listener.AllocateAsync();
            await using var server = await listener.AcceptAsync();
            await using var factory = offer.CreateLocalClientTransportFactory();
            var input = (AnonymousPipeServerStream)GetStream(server, "_inputStream");
            var output = (AnonymousPipeServerStream)GetStream(server, "_outputStream");
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var open = Task.Run(async () =>
            {
                await start.Task;
                try { return await factory.ConnectAsync(timeout.Token); }
                catch (ObjectDisposedException) { return null; }
            });
            var close = Task.Run(async () => { await start.Task; await factory.DisposeAsync(); });
            start.SetResult();
            await close.WaitAsync(timeout.Token);
            await using var client = await open.WaitAsync(timeout.Token);
            if (client == null)
            {
                Ensure(input.ClientSafePipeHandle.IsClosed && output.ClientSafePipeHandle.IsClosed,
                    "factory won disposal without closing its pair");
                continue;
            }
            await client.Output.WriteAsync(new byte[] { 8 }, timeout.Token);
            var result = await server.Input.ReadAsync(timeout.Token);
            Ensure(result.Buffer.Length == 1 && result.Buffer.FirstSpan[0] == 8, "handed-off connection was revoked");
            server.Input.AdvanceTo(result.Buffer.End);
        }
    }

    [Test]
    public async Task FailedLocalClientConstructionReleasesTheOtherSideOfThePair()
    {
        await using var listener = new AnonymousPipeServerTransportListener(1);
        using var offer = await listener.AllocateAsync();
        await using var server = await listener.AcceptAsync();
        await using var factory = offer.CreateLocalClientTransportFactory();
        var input = (AnonymousPipeServerStream)GetStream(server, "_inputStream");
        var output = (AnonymousPipeServerStream)GetStream(server, "_outputStream");
        output.ClientSafePipeHandle.Dispose();
        var failure = await CaptureFailureAsync(factory.ConnectAsync().AsTask());
        Ensure(failure != null && input.ClientSafePipeHandle.IsClosed,
            "failed initialization of the first stream must release the second handle");
        await ExpectException<InvalidOperationException>(factory.ConnectAsync().AsTask());
    }

    [Test]
    public async Task LocalClientFactoryShouldRejectCopiedConsumedCompletedAndUnallocatedOffers()
    {
        await using var listener = new AnonymousPipeServerTransportListener(2);
        var offer = await listener.AllocateAsync();
        var copy = offer;
        await using var factory = offer.CreateLocalClientTransportFactory();
        ExpectLocalFactoryRejection(copy);
        var completed = await listener.AllocateAsync();
        completed.CompleteHandleTransfer();
        ExpectLocalFactoryRejection(completed);
        ExpectLocalFactoryRejection(new AnonymousPipeOffer("1", "2"));
    }

    private static Stream GetStream(ITransportConnection connection, string field)
        => (Stream)(typeof(AnonymousPipeTransportConnection)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection) ?? throw new Exception($"missing anonymous-pipe stream {field}"));

    private static void ExpectLocalFactoryRejection(AnonymousPipeOffer offer)
    {
        try
        {
            _ = offer.CreateLocalClientTransportFactory();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new Exception("an unavailable offer must reject local factory creation");
    }

    [Test]
    public async Task OfferShouldRedactHandlesAndCompleteParentHandleTransfer()
    {
        await using var transport = new AnonymousPipeServerTransportListener(1);
        var offer = await transport.AllocateAsync();
        var connection = await transport.AcceptAsync();
        await using var connectionScope = connection;

        Ensure(!offer.ToString().Contains(offer.InHandle, StringComparison.Ordinal) &&
               !offer.ToString().Contains(offer.OutHandle, StringComparison.Ordinal),
            "anonymous-pipe offer diagnostics must redact inheritable handles");
        await Assert.That(offer)
            .IsEqualTo(new AnonymousPipeOffer(offer.InHandle, offer.OutHandle));
        var completeTransfer = typeof(AnonymousPipeOffer).GetMethod("CompleteHandleTransfer");
        Ensure(completeTransfer is not null,
            "anonymous-pipe offers must let the parent complete handle transfer");

        completeTransfer!.Invoke(offer, null);
        completeTransfer.Invoke(offer, null);
        var input = (AnonymousPipeServerStream)(typeof(AnonymousPipeTransportConnection)
            .GetField("_inputStream", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection) ?? throw new Exception("missing anonymous-pipe input stream"));
        var output = (AnonymousPipeServerStream)(typeof(AnonymousPipeTransportConnection)
            .GetField("_outputStream", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection) ?? throw new Exception("missing anonymous-pipe output stream"));
        Ensure(input.ClientSafePipeHandle.IsClosed && output.ClientSafePipeHandle.IsClosed,
            "completing handle transfer must close both parent-side client-handle copies");
    }

    [Test]
    public async Task FailedClientConnectionAttemptShouldStillConsumeOneShotOffer()
    {
        await using var serverOutput = new AnonymousPipeServerStream(
            PipeDirection.Out,
            // With no inheritance, exposing the string transfers this test's client-handle ownership.
            HandleInheritability.None);
        await using var factory = new AnonymousPipeClientTransportFactory(
            serverOutput.GetClientHandleAsString(),
            "invalid-anonymous-pipe-handle");

        var firstFailure = await CaptureFailureAsync(factory.ConnectAsync().AsTask());
        var secondFailure = await CaptureFailureAsync(factory.ConnectAsync().AsTask());

        Ensure(firstFailure is not null,
            "the invalid second handle must fail the first connection attempt");
        Ensure(secondFailure is InvalidOperationException,
            $"a consumed one-shot offer must reject retry, not fail as {secondFailure?.GetType().Name ?? "success"}");
    }

    [Test]
    public async Task FullOfferQueueShouldFailFastAndDisposeShouldRejectFurtherOffers()
    {
        var transport = new AnonymousPipeServerTransportListener(2);
        try
        {
            _ = await transport.AllocateAsync();
            _ = await transport.AllocateAsync();

            await ExpectSharpLinkError(
                transport.AllocateAsync().AsTask(),
                SharpLinkErrorCode.ResourceExhausted);

            await transport.DisposeAsync();
            await ExpectException<ObjectDisposedException>(transport.AllocateAsync().AsTask());
        }
        finally
        {
            await transport.DisposeAsync();
        }
    }

    [Test]
    public async Task CanceledOfferShouldNotAllocateHandles()
    {
        await using var transport = new AnonymousPipeServerTransportListener(1);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await ExpectException<OperationCanceledException>(
            transport.AllocateAsync(cancellation.Token).AsTask());

        _ = await transport.AllocateAsync();
    }

    [Test]
    public async Task CanceledConsumerShouldNotPoisonOfferQueue()
    {
        await using var transport = new AnonymousPipeServerTransportListener(1);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await ExpectException<OperationCanceledException>(
            transport.AcceptAsync(cancellation.Token).AsTask());

        _ = await transport.AllocateAsync();
        var connection = await transport.AcceptAsync();
        await connection.DisposeAsync();
    }

    [Test]
    public async Task ConcurrentDisposeCallersShouldAwaitQueuedConnectionCleanup()
    {
        var transport = new AnonymousPipeServerTransportListener(1);
        var connection = new BlockingDisposeConnection();
        GetOffers(transport).Writer.TryWrite(connection);

        var first = transport.DisposeAsync().AsTask();
        await connection.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = transport.DisposeAsync().AsTask();
        var returnedBeforeCleanup = second.IsCompleted;
        connection.ReleaseDispose();
        await Task.WhenAll(first, second);

        Ensure(!returnedBeforeCleanup,
            "concurrent listener disposers must join queued connection cleanup");
    }

    [Test]
    public async Task DisposeShouldContinueAfterQueuedConnectionCleanupFailure()
    {
        var transport = new AnonymousPipeServerTransportListener(2);
        var first = new ThrowingDisposeConnection("first queued cleanup failed");
        var second = new TrackingDisposeConnection();
        GetOffers(transport).Writer.TryWrite(first);
        GetOffers(transport).Writer.TryWrite(second);

        var failure = await CaptureFailureAsync(transport.DisposeAsync().AsTask());

        Ensure(ContainsMessage(failure, "first queued cleanup failed"),
            "listener cleanup must retain the queued connection failure");
        Ensure(second.DisposeCount == 1,
            "listener cleanup must continue through later queued connections");
    }

    private static Channel<ITransportConnection> GetOffers(AnonymousPipeServerTransportListener transport)
        => (Channel<ITransportConnection>)(typeof(AnonymousPipeServerTransportListener)
            .GetField("_offers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(transport) ?? throw new Exception("missing anonymous-pipe offer queue"));

    private static async Task<Exception> CaptureFailureAsync(Task operation)
    {
        try
        {
            await operation;
            throw new Exception("expected listener cleanup failure");
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static bool ContainsMessage(Exception exception, string message)
    {
        if (exception.Message == message)
            return true;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
                if (ContainsMessage(inner, message))
                    return true;
            return false;
        }
        return exception.InnerException is { } nested && ContainsMessage(nested, message);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static async Task ExpectSharpLinkError(Task task, SharpLinkErrorCode code)
    {
        try
        {
            await task;
            throw new Exception($"expected {code}");
        }
        catch (SharpLinkException ex) when (ex.Code == code)
        {
        }
    }

    private static async Task ExpectException<TException>(Task task) where TException : Exception
    {
        try
        {
            await task;
            throw new Exception($"expected {typeof(TException).Name}");
        }
        catch (TException)
        {
        }
    }

    private class TrackingDisposeConnection : ITransportConnection
    {
        private readonly Pipe _input = new();
        private readonly Pipe _output = new();
        private int _disposeCount;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public PipeReader Input => _input.Reader;
        public PipeWriter Output => _output.Writer;
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;
        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        public virtual ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingDisposeConnection(string message) : TrackingDisposeConnection
    {
        public override ValueTask DisposeAsync()
        {
            _ = base.DisposeAsync();
            return ValueTask.FromException(new ApplicationException(message));
        }
    }

    private sealed class BlockingDisposeConnection : TrackingDisposeConnection
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource DisposeStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask DisposeAsync()
        {
            _ = base.DisposeAsync();
            DisposeStarted.TrySetResult();
            return new ValueTask(_release.Task);
        }

        internal void ReleaseDispose() => _release.TrySetResult();
    }
}
