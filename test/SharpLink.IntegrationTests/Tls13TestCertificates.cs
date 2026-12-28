using System;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SharpLink.Testing;

// A per-run CA with separate client/server EKUs. Never installs a trust anchor on the host.
internal sealed class Tls13TestCertificates : IDisposable
{
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2";
    private readonly X509Certificate2 _issuer;
    private readonly X509Certificate2 _root;
    internal X509Certificate2 Server { get; }
    internal X509Certificate2 Client { get; }

    internal Tls13TestCertificates()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ca = new CertificateRequest($"CN=SharpLink-{Guid.NewGuid():N}", key, HashAlgorithmName.SHA256);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        _issuer = ca.CreateSelfSigned(now.AddMinutes(-10), now.AddHours(2));
        _root = X509CertificateLoader.LoadCertificate(_issuer.RawData);
        Server = IssueLeaf("localhost", ServerAuth);
        Client = IssueLeaf("client.sharplink.test", ClientAuth);
    }

    internal X509Certificate2 IssueOtherClient() => IssueLeaf("other.sharplink.test", ClientAuth);

    private X509Certificate2 IssueLeaf(string name, string usage)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(usage) }, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var leaf = request.Create(_issuer, now.AddMinutes(-5), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
        using var signed = leaf.CopyWithPrivateKey(key);
        // Schannel needs a key usable by the OS TLS provider.
        return X509CertificateLoader.LoadPkcs12(signed.Export(X509ContentType.Pkcs12), password: null);
    }

    internal SslServerAuthenticationOptions ServerOptions(bool mutual)
    {
        var options = new SslServerAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls13,
            AllowTlsResume = false,
            ServerCertificateContext = SslStreamCertificateContext.Create(Server, null, offline: true),
            ClientCertificateRequired = mutual
        };
        if (mutual)
        {
            options.CertificateChainPolicy = Policy(ClientAuth, options.CertificateRevocationCheckMode);
            options.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                errors == SslPolicyErrors.None && chain is not null && Matches(certificate, Client);
        }
        return options;
    }

    internal static bool Matches(X509Certificate? actual, X509Certificate2 expected) =>
        actual is not null && expected.RawDataMemory.Span.SequenceEqual(actual.GetRawCertData());

    internal SslClientAuthenticationOptions ClientOptions(X509Certificate2? identity)
    {
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13,
            AllowTlsResume = false
        };
        options.CertificateChainPolicy = Policy(ServerAuth, options.CertificateRevocationCheckMode);
        if (identity is not null)
            options.ClientCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true);
        return options;
    }

    // Preserve the SslStream options' revocation setting when adding the isolated trust list.
    private X509ChainPolicy Policy(string usage, X509RevocationMode revocation) => new()
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        CustomTrustStore = { _root },
        ApplicationPolicy = { new Oid(usage) },
        RevocationMode = revocation,
        DisableCertificateDownloads = true
    };

    public void Dispose()
    {
        Client.Dispose();
        Server.Dispose();
        _root.Dispose();
        _issuer.Dispose();
    }
}
