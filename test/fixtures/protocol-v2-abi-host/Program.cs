using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using SharpLink.Abstractions;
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
    var legacy = args[1] == "2.0.3";
    var expectedAbi = legacy
        ? "sharplink-2.0-api4-rpcchannel-codec-provider-v1"
        : "sharplink-3.0-api5-prepared-contract-v1";
    // Read the old locator without instantiating a potentially incompatible manifest.
    var locator = assembly.GetCustomAttributesData().Single(attribute =>
        attribute.AttributeType == typeof(SharpLinkGeneratedAssemblyManifestAttribute));
    var fields = locator.ConstructorArguments;
    if (fields.Count != 5 || fields[0].Value is not Type owner || owner.Assembly != assembly ||
        !object.Equals(fields[1].Value, legacy ? 4 : 5) || !object.Equals(fields[2].Value, 2) ||
        !object.Equals(fields[3].Value, args[1]) || !object.Equals(fields[4].Value, expectedAbi))
    {
        throw new InvalidOperationException("Unexpected published generator, API, protocol or ABI identity.");
    }

    var registration = client.RegisterAssembly(assembly);
    if (legacy)
    {
        if (registration.Succeeded ||
            registration.Error is not { Code: SharpLinkAssemblyRegistrationErrorCode.IncompatibleManifest } error)
        {
            throw new InvalidOperationException($"Expected an API 4 rejection, got {registration}.");
        }
        Console.WriteLine($"ABI IncompatibleManifest: {error.Message}");
    }
    else
    {
        if (!registration.Succeeded || registration.Error is not null)
            throw new InvalidOperationException($"Published generated assembly rejected: {registration.Error}");
        Console.WriteLine($"ABI Registered {args[1]} {expectedAbi}");
    }
}
finally
{
    loader.Unload();
}
