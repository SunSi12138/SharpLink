global using System.Net;
global using System.Net.Quic;
global using System.Net.Security;
global using System.Security.Authentication;
global using System.Security.Cryptography.X509Certificates;
global using SharpLink.Abstractions;
global using SharpLink.Client;
global using SharpLink.Server;
using System.Runtime.Versioning;
using System.Security.Cryptography;

[assembly: SupportedOSPlatform("linux")]
[assembly: SupportedOSPlatform("windows")]
[assembly: SupportedOSPlatform("macos")]

namespace SharpLink.Transport.Quic.Tests;

internal sealed class TestCertificates : IDisposable
{
    internal X509Certificate2 Root { get; }
    internal X509Certificate2 Server { get; }

    internal TestCertificates()
    {
        var now = DateTimeOffset.UtcNow;
        using var issuerKey = RSA.Create(2048);
        var issuer = new CertificateRequest($"CN=SharpLink test {Guid.NewGuid():N}", issuerKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        issuer.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        issuer.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        issuer.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(issuer.PublicKey, false));
        using var ca = issuer.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        using var leaf = request.Create(ca, now.AddMinutes(-2), now.AddHours(12), RandomNumberGenerator.GetBytes(16));
        Server = WithServerKey(leaf, key);
        Root = X509CertificateLoader.LoadCertificate(ca.RawData);
    }

    private static X509Certificate2 WithServerKey(X509Certificate2 leaf, RSA key)
    {
        // Schannel needs a key container. Let the loader manage its lifetime
        // with the certificate and keep the PFX out of the filesystem.
        if (!OperatingSystem.IsWindows())
            return leaf.CopyWithPrivateKey(key);
        using var signed = leaf.CopyWithPrivateKey(key);
        var pkcs12 = signed.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pkcs12, password: null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs12);
        }
    }

    internal static SslClientAuthenticationOptions ClientTls(X509Certificate2 root) => new()
    {
        TargetHost = "localhost",
        EnabledSslProtocols = SslProtocols.Tls13,
        CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            CustomTrustStore = { root },
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true
        }
    };

    public void Dispose()
    {
        Server.Dispose();
        Root.Dispose();
    }
}
