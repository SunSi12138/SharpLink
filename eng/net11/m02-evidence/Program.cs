using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;

const int RuntimeAsync = 0x2000;
const string StateMachine = "System.Runtime.CompilerServices.AsyncStateMachineAttribute";
const string Iterator = "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute";
const string Builder = "System.Runtime.CompilerServices.AsyncMethodBuilderAttribute";
const string TargetFramework = "System.Runtime.Versioning.TargetFrameworkAttribute";

var shipping = args is ["verify", _, _, "--shipping"];
if ((!shipping && args.Length != 3) || args is not [var operation, var directory, var row, ..] ||
    operation is not ("verify" or "smoke") ||
    row is not ("net10" or "net11-default" or "net11-feature"))
{
    Console.Error.WriteLine("Usage: M02Evidence <verify|smoke> <benchmark-output> <net10|net11-default|net11-feature> [--shipping (verify only)]");
    return 2;
}

var root = Path.GetFullPath(directory);
var runtimeMajor = row == "net10" ? 10 : 11;
var feature = row == "net11-feature";

try
{
    if (operation == "verify")
    {
        Verify();
    }
    else
    {
        await SmokeAsync();
    }

    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception);
    return 1;
}

void Verify()
{
    List<(string, string, int, bool, bool)> client = [
        ("SharpLinkClient", "AwaitPooledLogicalInvocationAsync", 1, false, true),
        ("SharpLinkModuleRpcChannel", "AwaitAsync", 3, false, false),
        ("SharpLinkModuleRpcChannel", "EnumerateModuleServerStream", 1, true, false)];
    if (shipping)
        client.Add(("SharpLinkClient", "ObservePooledUnaryAsync", 1, false, true));
    Check("SharpLink.Client", client.ToArray());
    Check("SharpLink.Runtime", ("ReadOwnershipPipeReader", "AwaitReadAsync", 1, false, true));
    // In the shipping tree AwaitDispatchRpcAsync is a synchronous permit selector.
    // The suspended response and composed middleware have separate pooled continuations.
    if (shipping)
    {
        Check("SharpLink.Server", ("SharpLinkServer", "DispatchRequestAsync", 1, false, false),
            ("SharpLinkServer", "AwaitDispatchRpcCoreAsync", 1, false, true),
            ("SharpLinkServer", "InvokeComposedServerInterceptorsAsync", 1, false, true));
    }
    else
    {
        Check("SharpLink.Server", ("SharpLinkServer", "DispatchRequestAsync", 1, false, false),
            ("SharpLinkServer", "AwaitDispatchRpcAsync", 1, false, false));
    }
    Check("SharpLink.Abstractions", ("RpcInvocationExtensions", "AsVoid", 1, false, false));
    // Interface hash of IClientBridgeRpc; require exactly its three generated result helpers.
    Check("SharpLink.Benchmarks", ("__Stub_00FD15F4541AF223", "__AwaitValueTaskResultAsync_*", 3, false, false),
        ("ClientProxyRpcBridgeBenchmarks", "Values", 1, true, false));
    Console.WriteLine($"LOWERING PASS ({row})");
}

void Check(string assembly, params (string Type, string Method, int Count, bool Iterator, bool Builder)[] checks)
{
    var path = Path.Combine(root, assembly + ".dll");
    using var stream = File.OpenRead(path);
    var digest = Convert.ToHexString(SHA256.HashData(stream));
    stream.Position = 0;
    using var pe = new PEReader(stream);
    var md = pe.GetMetadataReader();
    var frameworks = md.GetAssemblyDefinition().GetCustomAttributes()
        .Where(handle => AttributeName(md, handle) == TargetFramework).ToArray();
    Require(frameworks.Length == 1, $"{assembly}: missing or ambiguous target-framework metadata.");
    var value = md.GetBlobReader(md.GetCustomAttribute(frameworks[0]).Value);
    Require(value.ReadUInt16() == 1 && value.ReadSerializedString() == $".NETCoreApp,Version=v{runtimeMajor}.0",
        $"{assembly}: unexpected target framework for {row}.");
    Console.WriteLine($"{assembly}\t{md.GetGuid(md.GetModuleDefinition().Mvid)}\t{digest}");
    foreach (var check in checks)
    {
        var types = md.TypeDefinitions.Select(md.GetTypeDefinition)
            .Where(type => md.GetString(type.Name) == check.Type).ToArray();
        Require(types.Length == 1, $"{assembly}: expected one type named {check.Type}; found {types.Length}.");
        var methods = types[0].GetMethods().Select(md.GetMethodDefinition).Where(method =>
            check.Method.EndsWith('*')
                ? md.GetString(method.Name).StartsWith(check.Method[..^1], StringComparison.Ordinal)
                : md.GetString(method.Name) == check.Method).ToArray();
        Require(methods.Length == check.Count,
            $"{assembly}: expected {check.Count} {check.Type}.{check.Method} methods; found {methods.Length}.");
        foreach (var method in methods)
        {
            var name = md.GetString(method.Name);
            var attrs = method.GetCustomAttributes().Select(handle => AttributeName(md, handle)).ToArray();
            var flags = (int)method.ImplAttributes;
            var expectedRuntimeAsync = feature && !check.Iterator;
            Console.WriteLine($"  {check.Type}::{name}\t0x{flags:X4}\t{string.Join(",", attrs.Where(attr =>
                attr is StateMachine or Iterator or Builder))}");
            Require(((flags & RuntimeAsync) != 0) == expectedRuntimeAsync &&
                attrs.Contains(StateMachine) == (!expectedRuntimeAsync && !check.Iterator) &&
                attrs.Contains(Iterator) == check.Iterator && attrs.Contains(Builder) == check.Builder,
                $"{assembly}: unexpected lowering of {check.Type}.{name} for {row}.");
        }
    }
}

static string AttributeName(MetadataReader md, CustomAttributeHandle handle)
{
    var ctor = md.GetCustomAttribute(handle).Constructor;
    if (ctor.Kind == HandleKind.MemberReference)
    {
        var parent = md.GetMemberReference((MemberReferenceHandle)ctor).Parent;
        if (parent.Kind == HandleKind.TypeReference)
        {
            var type = md.GetTypeReference((TypeReferenceHandle)parent);
            return md.GetString(type.Namespace) + "." + md.GetString(type.Name);
        }

        if (parent.Kind == HandleKind.TypeDefinition)
            return Name(md.GetTypeDefinition((TypeDefinitionHandle)parent));
    }
    else if (ctor.Kind == HandleKind.MethodDefinition)
    {
        var type = md.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType();
        return Name(md.GetTypeDefinition(type));
    }

    return "";

    string Name(TypeDefinition type) => md.GetString(type.Namespace) + "." + md.GetString(type.Name);
}

async Task SmokeAsync()
{
    Require(Environment.Version.Major == runtimeMajor && RuntimeFeature.IsDynamicCodeCompiled,
        $"Expected .NET {runtimeMajor} JIT, got {RuntimeInformation.FrameworkDescription}.");
    Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; serverGC={GCSettings.IsServerGC}");
    var loader = AssemblyLoadContext.Default;
    loader.Resolving += (context, name) =>
    {
        var file = Path.Combine(root, name.Name + ".dll");
        return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
    };
    var benchmark = loader.LoadFromAssemblyPath(Path.Combine(root, "SharpLink.Benchmarks.dll"));
    var type = benchmark.GetType("SharpLink.Benchmarks.ClientProxyRpcBridgeBenchmarks", throwOnError: true)!;
    var fixture = Activator.CreateInstance(type)!;
    Task Lifecycle(string name) => (Task)type.GetMethod(name)!.Invoke(fixture, null)!;
    ValueTask<int> Call(string name) => (ValueTask<int>)type.GetMethod(name)!.Invoke(fixture, null)!;
    await Lifecycle("Setup").WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
    try
    {
        for (var index = 0; index < 8; index++)
        {
            await Expect("Unary_ValueTask", 2);
            await Expect("Latency_ValueTask", 2);
            await Expect("ClientStream_ValueTask", 120);
        }
        foreach (var assembly in new[] { "SharpLink.Abstractions", "SharpLink.Runtime", "SharpLink.Server",
            "SharpLink.Client", "SharpLink.Benchmarks" })
        {
            var loaded = loader.Assemblies.Single(item => item.GetName().Name == assembly);
            Require(loaded.Location == Path.Combine(root, assembly + ".dll"), $"Wrong loaded assembly: {assembly}");
            Console.WriteLine($"{assembly}\t{loaded.ManifestModule.ModuleVersionId}\t{loaded.Location}");
        }
    }
    finally
    {
        await Lifecycle("Cleanup").WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
    }

    Console.WriteLine($"SMOKE PASS ({row}): eight successful calls each of sync Unary, delayed Unary, and client streaming.");
    async Task Expect(string method, int expected)
    {
        var actual = await Call(method).AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Require(actual == expected, $"{method} returned {actual}, expected {expected}.");
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
