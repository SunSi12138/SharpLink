using System.Reflection;
using System.Runtime.Loader;

// A plain console host, no TUnit engine, test discovery, or telemetry listener.
// Use the exact previously built unit-test assembly and its dependency graph.
// Each process runs precisely one of the three displaced argument rows.
if (args.Length != 2)
    throw new ArgumentException("Usage: IsolatedProbe SharpLink.UnitTests.dll registration-race|inline|async");

var assemblyPath = Path.GetFullPath(args[0]);
var resolver = new AssemblyDependencyResolver(assemblyPath);
AssemblyLoadContext.Default.Resolving += (context, name) =>
    resolver.ResolveAssemblyToPath(name) is { } path ? context.LoadFromAssemblyPath(path) : null;

var (duringRegistration, inlineProducer) = args[1] switch
{
    "registration-race" => (true, false),
    "inline" => (false, true),
    "async" => (false, false),
    _ => throw new ArgumentException("Unknown completion schedule")
};

var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
var type = assembly.GetType("SharpLink.UnitTests.Server.SharpLinkServerInvocationTests", throwOnError: true)!;
var method = type.GetMethod("ReadyInvocationPreservesBehaviorAcrossCompletionAndContextSchedules",
    BindingFlags.Public | BindingFlags.Instance, null, [typeof(bool), typeof(bool), typeof(bool)], null)
    ?? throw new MissingMethodException(type.FullName, "ReadyInvocationPreservesBehaviorAcrossCompletionAndContextSchedules");
var fixture = Activator.CreateInstance(type) ?? throw new InvalidOperationException("Fixture creation failed");
Console.WriteLine($"Isolated PID={Environment.ProcessId}; schedule={args[1]}; test assembly={assembly.Location}");
try
{
    // The body retains the Activity-Off precondition, direct-source path
    // assertion and all behavior/physical-lifetime checks. Exceptions fail
    // this process, including any failure of the no-listener precondition.
    await ((Task)method.Invoke(fixture, [duringRegistration, false, inlineProducer])!)
        .WaitAsync(TimeSpan.FromSeconds(30));
    Console.WriteLine($"PASS isolated {args[1]}");
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception);
    return 1;
}
return 0;
