using System.Security.Cryptography;

namespace SharpLink.Transport.Quic.Tests;

// One disposable client/server pair. The opaque payload is sent only inside TLS.
internal sealed class ProbeCredential : IDisposable
{
    private const int Size = 32;
    internal const string Subject = "authenticated-probe";
    private readonly byte[] _key = new byte[Size];

    private ProbeCredential() { }

    internal static ProbeCredential Random()
    {
        var credential = new ProbeCredential();
        RandomNumberGenerator.Fill(credential._key);
        return credential;
    }

    internal static ProbeCredential? ReadForEndpoint(IPEndPoint endpoint)
    {
        // Keep the standalone loopback interop CLI. Both non-loopback transports
        // require an anonymous pipe from the network runner, never a command-line token.
        if (IPAddress.IsLoopback(endpoint.Address))
            return null;
        if (!Console.IsInputRedirected)
            throw new InvalidOperationException("Non-loopback probes require private redirected stdin.");

        var credential = new ProbeCredential();
        try
        {
            using var input = Console.OpenStandardInput();
            input.ReadExactly(credential._key);
            return credential;
        }
        catch
        {
            credential.Dispose();
            throw;
        }
    }

    internal ISharpLinkClientAuthenticator Client() => SharpLinkAuthenticator.CreateClient(
        _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(_key));

    internal ISharpLinkServerAuthenticator Server() => SharpLinkAuthenticator.CreateServer((request, _) =>
        ValueTask.FromResult(CryptographicOperations.FixedTimeEquals(request.Payload.Span, _key)
            ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext(subject: Subject))
            : SharpLinkAuthenticationResult.Reject()));

    public void Dispose() => CryptographicOperations.ZeroMemory(_key);
}
