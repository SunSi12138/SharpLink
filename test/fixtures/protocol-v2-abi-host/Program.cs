using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink;
using SharpLink.Abstractions.Generated;

// This executable has no static RPC contracts. Build before touching the plug-in so that
// registration must go through the candidate's dynamic loader, even with module initializers.
if (args.Length != 3)
    throw new ArgumentException("Expected a generated assembly path, generator version and host package version.");

var expectedHost = new Version(args[2] + ".0");
if (typeof(SharpLinkNode).Assembly.GetName().Version != expectedHost ||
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
        "4.1.0" => 6,
        var version when version == args[2] && expectedHost.Major == 5 => 7,
        _ => throw new ArgumentException("Unsupported source package.")
    };
    var expectedAbi = api switch
    {
        4 => "sharplink-2.0-api4-rpcchannel-codec-provider-v1",
        5 => "sharplink-3.0-api5-prepared-contract-v1",
        6 => "sharplink-4.0-api6-route64-schema-v1",
        _ => SharpLinkGeneratedManifestVersions.AbiIdentity
    };
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var ct = deadline.Token;
    await using var server = SharpLinkNode.CreateBuilder().ListenTcp("in", IPAddress.Loopback, 0)
        .AllowAnonymous("in").Build();
    var assembly = loader.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
    if (api != 7)
    {
        try
        {
            await using var unexpected = await server.ImportModuleAsync(assembly, ct);
            throw new InvalidOperationException("An incompatible assembly was accepted.");
        }
        catch (RpcChangeException error) when (error.Code == RpcChangeCode.InvalidManifest &&
            error.Message.Contains($"API {api}/7", StringComparison.Ordinal) &&
            error.Message.Contains($"Protocol {(api == 6 ? 3 : 2)}/4", StringComparison.Ordinal) &&
            error.Message.Contains($"Generator '{args[1]}'", StringComparison.Ordinal) &&
            error.Message.Contains($"ABI '{expectedAbi}'/{SharpLinkGeneratedManifestVersions.AbiIdentity},",
                StringComparison.Ordinal))
        {
            Console.WriteLine($"ABI IncompatibleManifest: {error.Message}");
        }
    }
    else
    {
        await using var imported = await server.ImportModuleAsync(assembly, ct);
        var locator = assembly.GetCustomAttribute<SharpLinkGeneratedAssemblyManifestAttribute>();
        if (locator is not { ApiVersion: 7, ProtocolVersion: 4, SchemaVersion: 1 } ||
            locator.ManifestType.Assembly != assembly || locator.GeneratorVersion != args[1] ||
            locator.AbiIdentity != expectedAbi)
            throw new InvalidOperationException("Unexpected generated manifest locator.");
        Console.WriteLine($"ABI Registered {args[1]} {expectedAbi}");
        await using var services = await server.CreateServiceAsync(assembly, Expose.On("in"), ct);
        var schema = VerifySchema(assembly, locator.ManifestType, args[1]);
        await server.StartAsync(ct);
        var port = ((IPEndPoint)server.GetLocalEndPoint("in")!).Port;
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("out", "127.0.0.1", port)
            .AllowAnonymous("out").Build();
        await using var contract = await client.ImportModuleAsync(assembly, ct);
        await client.StartAsync(ct);
        var peer = await client.ConnectAsync("out", ct);
        var invoke = assembly.GetType("SharpLink.ProtocolV2CrossVersion.SchemaProbe", throwOnError: true)!
            .GetMethod("InvokeAsync", BindingFlags.Static | BindingFlags.Public)!
            .CreateDelegate<Func<PeerSession, Task<int>>>();
        var result = await invoke(peer).WaitAsync(ct);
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
    const int enumWireKind = 18; // SchemaTypeKind.Enum
    var state = root.GetProperty("types").EnumerateArray()
        .Single(type => type.GetProperty("kind").GetInt32() == enumWireKind);
    if (root.GetProperty("contractName").GetString() != contract.Name || root.TryGetProperty("enums", out _) ||
        state.GetProperty("name").GetString() != "SharpLink.ProtocolV2CrossVersion.AbiState")
        throw new InvalidOperationException("Expected a discoverable enum contract without declarations.");

    using var enhanced = JsonDocument.Parse(effective);
    var members = enhanced.RootElement.GetProperty("enums").EnumerateArray().Single().GetProperty("members");
    if (!portable || !members.EnumerateArray().Any(member =>
            member.GetProperty("name").GetString() == "Complete" && member.GetProperty("value").GetString() == "42"))
        throw new InvalidOperationException("The generated manifest must prove portability and expose enum declarations.");
    return $"enriched portable={portable}";
}
