using System.Diagnostics;
using System.Net.Sockets;
using SharpLink.Runtime;

namespace SharpLink.Transport.Quic.Tests;

internal static partial class TransportCases
{
    private static async Task RunProcessMatrixAsync(TestCertificates certs, Pressure pressure,
        bool sharedMemory, CancellationToken token)
    {
        var name = $"sl-child-{Guid.NewGuid():N}";
        await RunProcessAsync("tcp", new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0), options: TcpWindow(pressure)),
            "", certs, pressure, token);
        await RunProcessAsync("tls", new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0),
            options: TcpWindow(pressure),
            tlsOptions: new SslServerAuthenticationOptions { ServerCertificate = certs.Server, EnabledSslProtocols = SslProtocols.Tls13 }),
            "", certs, pressure, token);
        if (Socket.OSSupportsUnixDomainSockets)
        {
            var path = Path.Combine(Path.GetTempPath(), name);
            await RunProcessAsync("uds", new SocketServerTransportListener(new UnixDomainSocketEndPoint(path)),
                path, certs, pressure, token);
        }
        else Unsupported("uds", "Unix-domain sockets are unavailable.");
        await RunProcessAsync("pipe", new NamedPipeServerTransportListener(name), name, certs, pressure, token);
        await using (var pipes = new AnonymousPipeServerTransportListener())
        {
            using var offer = await pipes.AllocateAsync(token);
            await RunProcessAsync("anonymous", pipes, offer.InHandle, certs, pressure, token, offer);
        }
        if (sharedMemory)
            await RunProcessAsync("shared-memory", new SharedMemoryServerTransportListener(name), name, certs, pressure, token);
        if (QuicNodeExtensions.IsSupported)
        {
            var listener = await QuicServerTransportListener.ListenAsync(new IPEndPoint(IPAddress.Loopback, 0), certs.Server, token);
            await RunProcessAsync("quic", listener, "", certs, pressure, token);
        }
        else Unsupported("quic", "System.Net.Quic requires MsQuic and TLS 1.3.");

        void Unsupported(string backend, string reason)
        {
            if (pressure == Pressure.Race)
                Console.WriteLine($"UNSUPPORTED backend={backend} mode=separate-process reason={reason}");
        }
    }

    private static async Task RunProcessAsync(string backend, IServerTransportListener listener, string address,
        TestCertificates certs, Pressure pressure, CancellationToken token, AnonymousPipeOffer? offer = null)
    {
        await using var server = listener;
        Smoke.Progress($"{backend} separate-process {pressure}");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = linked.Token;
        if (address.Length == 0) address = ((IPEndPoint)server.LocalEndPoint!).ToString();
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            ArgumentList = { typeof(TransportCases).Assembly.Location, "--transport-child", backend }
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Transport child did not start.");
        try
        {
            offer?.CompleteHandleTransfer();
            // Descriptor details belong only to the two endpoints, not test logs.
            await process.StandardInput.WriteLineAsync(pressure.ToString().AsMemory(), ct);
            await process.StandardInput.WriteLineAsync(address.AsMemory(), ct);
            var extra = backend is "tls" or "quic" ? Convert.ToBase64String(certs.Root.RawData) : offer?.OutHandle ?? "";
            await process.StandardInput.WriteLineAsync(extra.AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
            var peer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var child = WaitForChildAsync();
            var exercise = RunServerAsync(server, pressure, peer.Task, () => resume.TrySetResult(), ct);
            await JoinAsync(exercise, child, linked, TerminateChild);
            if (pressure == Pressure.Race) Passed(backend, "separate-process");

            async Task WaitForChildAsync()
            {
                if (await process.StandardOutput.ReadLineAsync(ct) != "prefix")
                    throw new InvalidDataException($"No verified prefix from {backend} child.");
                peer.TrySetResult();
                await resume.Task.WaitAsync(ct);
                await process.StandardInput.WriteLineAsync("resume".AsMemory(), ct);
                await process.StandardInput.FlushAsync(ct);
                await process.WaitForExitAsync(ct);
                if (process.ExitCode != 0) throw new InvalidDataException($"{backend} child exited with {process.ExitCode}.");
            }
        }
        finally
        {
            await linked.CancelAsync();
            TerminateChild();
            await process.WaitForExitAsync(CancellationToken.None);
        }

        void TerminateChild()
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    internal static async Task<int> RunChildAsync(string backend)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = guard.Token;
        var pressure = Enum.Parse<Pressure>(await Console.In.ReadLineAsync(token) ?? throw new EndOfStreamException());
        var address = await Console.In.ReadLineAsync(token) ?? throw new EndOfStreamException();
        var extra = await Console.In.ReadLineAsync(token) ?? throw new EndOfStreamException();
        using var root = backend is "tls" or "quic" ? X509CertificateLoader.LoadCertificate(Convert.FromBase64String(extra)) : null;
        await using IClientTransportFactory factory = backend switch
        {
            "tcp" => new SocketClientTransportFactory(IPEndPoint.Parse(address), TcpWindow(pressure)),
            "tls" => new SocketClientTransportFactory(IPEndPoint.Parse(address), TcpWindow(pressure),
                tlsOptions: TestCertificates.ClientTls(root!)),
            "uds" => new SocketClientTransportFactory(new UnixDomainSocketEndPoint(address)),
            "pipe" => new NamedPipeClientTransportFactory(address),
            "anonymous" => new AnonymousPipeClientTransportFactory(address, extra),
            "shared-memory" => new SharedMemoryClientTransportFactory(address),
            "quic" => new QuicClientTransportFactory(IPEndPoint.Parse(address), "localhost", new() { PrivateRoot = root }),
            _ => throw new ArgumentException("Unknown transport.")
        };
        await RunCallerAsync(factory, pressure, async () =>
        {
            await Console.Out.WriteLineAsync("prefix");
            await Console.Out.FlushAsync(token);
            if (await Console.In.ReadLineAsync(token) != "resume") throw new EndOfStreamException();
        }, token);
        return 0;
    }
}
