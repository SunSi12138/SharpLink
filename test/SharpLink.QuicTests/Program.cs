using SharpLink.Sdk;

namespace SharpLink.Transport.Quic.Tests;

[RpcContract]
public interface IQuicEcho : IService
{
    ValueTask<int> Echo(int value, CancellationToken cancellationToken);
}

[RpcService]
public sealed class QuicEcho : IQuicEcho
{
    public int Offset { get; init; }

    public ValueTask<int> Echo(int value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(value + Offset);
    }
}

internal static partial class Smoke
{
    private static string _phase = "startup";

    internal static void Progress(string phase)
    {
        Volatile.Write(ref _phase, phase);
        Console.WriteLine($"{DateTimeOffset.UtcNow:O} QUIC_TEST {phase}");
    }

    private static async Task<int> Main(string[] args)
    {
        if (args.Contains("--verify-quic-unavailable") && args.Length != 1)
        {
            Console.Error.WriteLine("--verify-quic-unavailable must run alone in a fresh process.");
            return 2;
        }
        if (args is ["--transport-child", var backend])
            return await TransportCases.RunChildAsync(backend);
        if (args is ["--measure", ..]) return await TransportMeasure.RunAsync(args);
        // A dedicated thread still runs if native cleanup blocks the managed thread pool.
        using var done = new ManualResetEventSlim();
        var watchdog = new Thread(() =>
        {
            if (!done.Wait(TimeSpan.FromSeconds(150)))
                Environment.FailFast($"QUIC smoke timed out in {Volatile.Read(ref _phase)} on {Environment.OSVersion}.");
        })
        { IsBackground = true };
        watchdog.Start();
        try { return await RunAsync(args); }
        finally
        {
            done.Set();
            watchdog.Join();
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = guard.Token;
        if (args is ["--verify-quic-unavailable"])
            return await VerifyQuicUnavailableAsync(token);
        Progress("SessionAdapterSmoke.VerifyReaderAsync");
        await SessionAdapterSmoke.VerifyReaderAsync(token);
        Progress("SessionAdapterSmoke.VerifyWriterAsync");
        await SessionAdapterSmoke.VerifyWriterAsync();
        using var certs = new TestCertificates();
        Progress("TransportCases.RunAsync");
        await TransportCases.RunAsync(certs, token);
        if (!QuicNodeExtensions.IsSupported)
        {
            Console.WriteLine("UNSUPPORTED System.Net.Quic requires MsQuic and TLS 1.3.");
            return args.Contains("--require-quic") ? 2 : 0;
        }
        Progress("VerifyStreamsAsync");
        await VerifyStreamsAsync(certs, token);
        Progress("VerifyDisconnectAsync.false");
        await VerifyDisconnectAsync(certs, false, token);
        Progress("VerifyDisconnectAsync.true");
        await VerifyDisconnectAsync(certs, true, token);
        Progress("VerifyPoolAsync");
        await VerifyPoolAsync(certs, token);
        Progress("VerifyNativeOpenAsync");
        await VerifyNativeOpenAsync(certs, token);
        Progress("VerifyFullQueueShutdownAsync");
        await VerifyFullQueueShutdownAsync(certs, token);
        Progress("VerifySharedQueueBudgetAsync");
        await VerifySharedQueueBudgetAsync(certs, token);
        Progress("VerifyParentReplacementAsync");
        await VerifyParentReplacementAsync(certs, token);
        Progress("VerifyNodeAsync");
        await VerifyNodeAsync(certs, token);
        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
        var address = (IPEndPoint)listener.LocalEndPoint;
        using var other = new TestCertificates();
        Progress("ExpectCertificateFailureAsync.localhost");
        await ExpectCertificateFailureAsync(address, "localhost", other.Root, token);
        Progress("ExpectCertificateFailureAsync.wrong.invalid");
        await ExpectCertificateFailureAsync(address, "wrong.invalid", certs.Root, token);
        Progress("ExpectProtocolFailureAsync");
        await ExpectProtocolFailureAsync(address, certs.Root, token);
        await TransportCases.ExerciseAsync("quic", listener, new QuicClientTransportFactory(address, "localhost",
            new() { PrivateRoot = certs.Root }), token);
        Console.WriteLine($"QUIC_PASS runtime={Environment.Version} platform={Environment.OSVersion}");
        return 0;
    }

    private static async Task VerifyPoolAsync(TestCertificates certs, CancellationToken token)
    {
        await using var listener = await QuicServerTransportListener.ListenAsync(
            new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
        var options = new QuicTransportOptions
        {
            DialConnections = 2,
            SessionsPerConnection = 1,
            PendingSessions = 1,
            PrivateRoot = certs.Root
        };
        await using var factory = new QuicClientTransportFactory((IPEndPoint)listener.LocalEndPoint, "localhost", options);
        await using var first = (QuicSessionConnection)await factory.ConnectAsync(token);
        await using var second = (QuicSessionConnection)await factory.ConnectAsync(token);
        if (first.PhysicalConnectionId == second.PhysicalConnectionId || factory.ConnectionsOpened != 2)
            throw new InvalidDataException("Physical isolation limit ignored.");
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        var opening = factory.ConnectAsync(wait.Token).AsTask();
        if (opening.IsCompleted) throw new InvalidDataException("Expected an open waiting for capacity.");
        try
        {
            await using var unexpected = await factory.ConnectAsync(token);
            throw new InvalidDataException("Unbounded pending dials.");
        }
        catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.ResourceExhausted) { }
        wait.Cancel();
        await CancelledAsync(opening);
        var draining = factory.ConnectAsync(token).AsTask();
        await factory.DisposeAsync();
        await CancelledAsync(draining);
        if (factory.StreamsOpened != 2) throw new InvalidDataException("A cancelled dial escaped handoff.");

        static async Task CancelledAsync(Task<ITransportConnection> open)
        {
            try
            {
                await using var unexpected = await open;
                throw new InvalidDataException("Unexpected session.");
            }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task VerifyNodeAsync(TestCertificates certs, CancellationToken token)
    {
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var listener = SharpLinkNode.CreateBuilder()
            .ListenQuic("in", new IPEndPoint(IPAddress.Loopback, 0), certs.Server)
            .AllowAnonymous("in")
            .OnPeerConnected(session =>
            {
                accepted.TrySetResult(session);
                return default;
            }).Build();
        await using var server = await listener.CreateServiceAsync<IQuicEcho>(new QuicEcho { Offset = 1 }, Expose.On("in"), token);
        await listener.StartAsync(token);
        await using var dialer = SharpLinkNode.CreateBuilder()
            .DialQuic("out", (IPEndPoint)listener.GetLocalEndPoint("in")!, "localhost",
                new() { PrivateRoot = certs.Root })
            .AllowAnonymous("out").Build();
        await using var client = await dialer.CreateServiceAsync<IQuicEcho>(new QuicEcho { Offset = 2 }, Expose.On("out"), token);
        await dialer.StartAsync(token);
        await using var first = await dialer.OpenSessionAsync("out", token);
        var reverse = await accepted.Task.WaitAsync(token);
        if (await first.GetProxy<IQuicEcho>().Echo(41, token) != 42 ||
            await reverse.GetProxy<IQuicEcho>().Echo(40, token) != 42)
            throw new InvalidDataException("Bidirectional RPC failed.");
        await using var second = await dialer.OpenSessionAsync("out", token);
        await first.DisposeAsync();
        if (first.SessionId == second.SessionId || await second.GetProxy<IQuicEcho>().Echo(41, token) != 42)
            throw new InvalidDataException("Closing a session interrupted its sibling.");
    }
}
