using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Capabilities;
using SharpLink.Abstractions.Generated;
using SharpLink.Client;
using SharpLink.Server;

// This executable has no static RPC contracts. Build before touching the plug-in so that
// registration must go through the candidate's dynamic loader, even with module initializers.
if (args.Length != 3)
    throw new ArgumentException("Expected a generated assembly path, generator version and host package version.");

var expectedHost = new Version(args[2] + ".0");
if (typeof(SharpLinkClientBuilder).Assembly.GetName().Version != expectedHost ||
    typeof(SharpLinkServerBuilder).Assembly.GetName().Version != expectedHost ||
    typeof(SharpLinkGeneratedAssemblyManifestAttribute).Assembly.GetName().Version != expectedHost)
{
    throw new InvalidOperationException("Wrong SharpLink host assembly version.");
}

var loader = new AssemblyLoadContext("published", isCollectible: true);
try
{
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
    var builder = api == 6 ? SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback) : null;
    var port = builder is null ? 1 : ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
    await using var server = builder?.Build();
    await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
        .UseTcp(IPAddress.Loopback.ToString(), port).Build();
    var assembly = loader.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
    if (client is not ISharpLinkAssemblyRegistry clientRegistry)
        throw new InvalidOperationException("Built-in endpoint has no assembly registry.");
    var registration = clientRegistry.RegisterAssembly(assembly);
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

        if (server is null)
            throw new InvalidOperationException("Missing API 6 service host.");
        if (server is not ISharpLinkAssemblyRegistry serverRegistry)
            throw new InvalidOperationException("Built-in endpoint has no assembly registry.");
        var service = serverRegistry.RegisterAssembly(assembly);
        if (!service.Succeeded || service.Error is not null)
            throw new InvalidOperationException($"Generated service rejected: {service.Error}");
        var schema = VerifySchema(assembly, locator.ManifestType, args[1]);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await server.StartAsync(deadline.Token);
        await client.ConnectAsync(deadline.Token);
        var invoke = assembly.GetType("SharpLink.ProtocolV2CrossVersion.SchemaProbe", throwOnError: true)!
            .GetMethod("InvokeAsync", BindingFlags.Static | BindingFlags.Public)!
            .CreateDelegate<Func<ISharpLinkClient, Task<int>>>();
        var result = await invoke(client).WaitAsync(deadline.Token);
        if (result != 42)
            throw new InvalidOperationException($"Unexpected generated proxy response: {result}.");
        Console.WriteLine($"ABI Schema {args[1]} {schema} rpc={result}");
    }
}
finally
{
    loader.Unload();
}

static string VerifySchema(Assembly assembly, Type manifestType, string version)
{
    var reference = assembly.GetReferencedAssemblies().Single(name => name.Name == "SharpLink.Abstractions");
    if (reference.Version != new Version(version + ".0"))
        throw new InvalidOperationException($"Wrong plug-in reference: {reference}.");

    var manifest = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().OfType<ISharpLinkGeneratedSchemaManifest>()
        .Single(item => item.OwnerAssembly == assembly && item.GetType() == manifestType);
    var contract = assembly.GetType("SharpLink.ProtocolV2CrossVersion.IAbiStates", throwOnError: true)!;
    var original = manifest.GetSchema(contract).ToArray();
    var effective = manifest.GetSchemaWithEnumMembers(contract).ToArray();
    var portable = manifest.IsPortableContract(contract);
    if (original.Length == 0 || !SharpLinkGeneratedSchemas.Get(contract).SequenceEqual(effective))
        throw new InvalidOperationException("Local schema lookup did not use the plug-in manifest.");

    using var document = JsonDocument.Parse(original);
    var root = document.RootElement;
    // Inspect the generated wire document without installing the optional schema interpreter.
    const int enumWireKind = 18; // SchemaTypeKind.Enum on both API 6 wire profiles.
    var state = root.GetProperty("types").EnumerateArray()
        .Single(type => type.GetProperty("kind").GetInt32() == enumWireKind);
    if (root.GetProperty("contractName").GetString() != contract.Name || root.TryGetProperty("enums", out _) ||
        state.GetProperty("name").GetString() != "SharpLink.ProtocolV2CrossVersion.AbiState")
        throw new InvalidOperationException("Expected a discoverable enum contract without declarations.");

    if (version == "4.0.0")
    {
        if (portable || !original.AsSpan().SequenceEqual(effective))
            throw new InvalidOperationException("API 6 defaults must retain all original bytes and supply no portability proof.");
        return $"original portable={portable}";
    }

    using var enhanced = JsonDocument.Parse(effective);
    var members = enhanced.RootElement.GetProperty("enums").EnumerateArray().Single().GetProperty("members");
    if (!portable || !members.EnumerateArray().Any(member =>
            member.GetProperty("name").GetString() == "Complete" && member.GetProperty("value").GetString() == "42"))
        throw new InvalidOperationException("The candidate must prove portability and expose enum declarations.");
    return $"enriched portable={portable}";
}
