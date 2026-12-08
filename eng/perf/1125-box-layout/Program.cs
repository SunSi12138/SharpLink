using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using SharpLink.Abstractions;

internal static class Program
{
    private const BindingFlags AllInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags AllTypes = BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type ClientType = Assembly.Load("SharpLink.Client").GetType("SharpLink.Client.SharpLinkClient", throwOnError: true)!;
    private static readonly Type VoidResult = typeof(Task).Assembly.GetType("System.Threading.Tasks.VoidTaskResult", throwOnError: true)!;
    private static readonly Type OpenBox = typeof(AsyncTaskMethodBuilder<>).GetNestedTypes(AllTypes)
        .Single(t => t.Name == "AsyncStateMachineBox`1");
    private static readonly MethodInfo UnsafeSize = typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf), BindingFlags.Public | BindingFlags.Static)!;

    private readonly struct WiderRequest(long a, long b, long c)
    {
        public readonly long A = a, B = b, C = c;
    }

    private static int StructBytes(Type t) => (int)UnsafeSize.MakeGenericMethod(t).Invoke(null, null)!;

    // Allocate the actual closed CLR class, not a guessed object header.
    // An uninitialized box is never consumed as a task and never runs MoveNext.
    // Require repeated identical charges; isolated positive runtime charges are not object bytes.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ObjectBytes(Type t)
    {
        const int count = 4096;
        static long Sample(Type type)
        {
            object? keepAlive = null;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < count; i++)
                keepAlive = RuntimeHelpers.GetUninitializedObject(type);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            GC.KeepAlive(keepAlive);
            return bytes;
        }
        for (int i = 0; i < 32; i++)
            GC.KeepAlive(RuntimeHelpers.GetUninitializedObject(t));
        _ = Sample(t);
        Span<long> samples = stackalloc long[9];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = Sample(t);
        long minimum = long.MaxValue;
        foreach (var bytes in samples)
            minimum = Math.Min(minimum, bytes);
        int repeats = 0;
        foreach (var bytes in samples)
            repeats += bytes == minimum ? 1 : 0;
        if (minimum <= 0 || minimum % count != 0 || repeats < 5)
            throw new InvalidOperationException($"No stable charge for {t}: {string.Join(",", samples.ToArray())}");
        return checked((int)(minimum / count));
    }

    private static object Inspect(string role, MethodInfo source, Type[] genericArguments, Type result)
    {
        var stateType = source.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
            ?? throw new InvalidOperationException($"Missing compiler state machine for {source}");
        if (stateType.IsGenericTypeDefinition)
            stateType = stateType.MakeGenericType(genericArguments);
        if (!stateType.IsValueType || !typeof(IAsyncStateMachine).IsAssignableFrom(stateType))
            throw new InvalidOperationException($"Expected optimized Release struct: {stateType}");
        var closedBox = OpenBox.MakeGenericType(result, stateType);
        if (!closedBox.GetFields(AllInstance).Any(f => f.FieldType == stateType))
            throw new InvalidOperationException($"Runtime box doesn't hold the actual target frame: {closedBox}");
        return new
        {
            role,
            source = source.Name,
            arguments = genericArguments.Length == 0 ? new[] { "no-generic-arguments" } : genericArguments.Select(t => t.Name).ToArray(),
            stateMachine = stateType.ToString(),
            stateBytes = StructBytes(stateType),
            boxBytes = ObjectBytes(closedBox),
            taskBaseBytes = ObjectBytes(closedBox.BaseType!),
            fields = stateType.GetFields(AllInstance).Select(f => new { f.Name, type = f.FieldType.ToString() }).ToArray()
        };
    }

    private static MethodInfo Method(Type type, string name) => type.GetMethods(AllInstance).Single(m => m.Name == name);

    private static MethodInfo ObservedCompletion()
        => ClientType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic).Single(m =>
            m.Name == "ObserveCallAsync" && !m.IsGenericMethod && m.GetParameters()[0].ParameterType == typeof(ValueTask));

    private static void Main()
    {
        Type[] requestTypes = [typeof(RpcEmptyRequest), typeof(int), typeof(string), typeof(WiderRequest)];
        var terminal = ClientType.GetNestedTypes(AllTypes).Single(t => t.Name == "OneWayInterceptorState`2");
        var records = requestTypes.SelectMany(request => new[]
        {
            Inspect("shared physical plain core (also used by observed/intercepted false arm)",
                Method(ClientType, "InvokeOneWayPlainCoreAsync"), [request], VoidResult),
            Inspect("outer observed wrapper",
                Method(ClientType, "StartObservedOneWay"), [request, typeof(RpcNoClientStreams)], typeof(ValueTask)),

            Inspect("outer observed pending completion",
                ObservedCompletion(), [], VoidResult),
            Inspect("outer interceptor terminal",
                Method(terminal, "InvokeTerminalAsync"), [request, typeof(RpcNoClientStreams)], typeof(SharpLinkClientInvocationResult))
        }).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            runtime = Environment.Version.ToString(),
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            assembly = ClientType.Assembly.FullName,
            scope = "Release compiler-generated fields and actual CoreCLR per-object allocation charge; no RPC timing",
            objectBytes = ObjectBytes(typeof(object)),
            records
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
