using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Client;

// This executable has no static RPC contracts. Build before touching the plug-in so that
// registration must go through the candidate's dynamic loader, even with module initializers.
if (args.Length != 3)
    throw new ArgumentException("Expected a generated assembly path, generator version and host package version.");

var expectedHost = new Version(args[2] + ".0");
if (typeof(SharpLinkClientBuilder).Assembly.GetName().Version != expectedHost ||
    typeof(SharpLinkGeneratedAssemblyManifestAttribute).Assembly.GetName().Version != expectedHost)
{
    throw new InvalidOperationException("Wrong SharpLink host assembly version.");
}

var loader = new AssemblyLoadContext("published", isCollectible: true);
try
{
    await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
        .UseTcp(IPAddress.Loopback.ToString(), 1).Build();
    var assembly = loader.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
    var api = args[1] switch
    {
        "2.0.3" => 4,
        "3.0.0" or "3.1.0" or "3.2.0" or "3.3.0" => 5,
        "4.0.0" or "4.1.0" => 6,
        _ => throw new ArgumentException("Unsupported source package.")
    };
    var expectedAbi = api switch
    {
        4 => "sharplink-2.0-api4-rpcchannel-codec-provider-v1",
        5 => "sharplink-3.0-api5-prepared-contract-v1",
        _ => SharpLinkGeneratedManifestVersions.AbiIdentity
    };
    var registration = client.RegisterAssembly(assembly);
    if (api != 6)
    {
        // Old locators no longer have a loadable CLR attribute in the v6 host.
        // The loader must read their original stamps before resolving a manifest type.
        if (registration.Succeeded ||
            registration.Error is not { Code: SharpLinkAssemblyRegistrationErrorCode.IncompatibleManifest } error ||
            !error.Message.Contains($"API {api}/6", StringComparison.Ordinal) ||
            !error.Message.Contains("Protocol 2/3", StringComparison.Ordinal) ||
            !error.Message.Contains($"Generator '{args[1]}'", StringComparison.Ordinal) ||
            !error.Message.Contains($"ABI '{expectedAbi}'/{SharpLinkGeneratedManifestVersions.AbiIdentity},",
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected a versioned API {api} rejection, got {registration}.");
        }
        Console.WriteLine($"ABI IncompatibleManifest: {error.Message}");
    }
    else
    {
        var locator = assembly.GetCustomAttribute<SharpLinkGeneratedAssemblyManifestAttribute>();
        if (locator is not { ApiVersion: 6, ProtocolVersion: 3 } ||
            locator.ManifestType.Assembly != assembly || locator.GeneratorVersion != args[1] ||
            locator.AbiIdentity != expectedAbi)
            throw new InvalidOperationException("Unexpected generated manifest locator.");
        if (!registration.Succeeded || registration.Error is not null)
            throw new InvalidOperationException($"Published generated assembly rejected: {registration.Error}");
        Console.WriteLine($"ABI Registered {args[1]} {expectedAbi}");
    }
}
finally
{
    loader.Unload();
}
