using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            Write(new
            {
                kind = "runtime",
                framework = RuntimeInformation.FrameworkDescription,
                runtimeVersion = Environment.Version.ToString(),
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                os = RuntimeInformation.OSDescription,
                serverGC = GCSettings.IsServerGC,
                latencyMode = GCSettings.LatencyMode.ToString(),
                gcConfiguration = GC.GetConfigurationVariables(),
                managedThread = Environment.CurrentManagedThreadId,
                gcConcurrentEnvironment = Environment.GetEnvironmentVariable("DOTNET_gcConcurrent"),
                coreLibPath = typeof(object).Assembly.Location
            });

            if (args.Length == 1 && args[0] == "controls")
                return Controls();
            if (args.Length == 2 && args[0] == "ordered")
                return Ordered(Path.GetFullPath(args[1]));
            throw new ArgumentException("Expected controls, or ordered <existing-unit-test.dll>.");
        }
        catch (Exception exception)
        {
            Write(new { kind = "harness-error", error = exception.ToString() });
            return 2;
        }
    }

    private static int Controls()
    {
        var empty = new long[16];
        var positive = new long[16];
        // Warm code and counter access before collecting either control series.
        for (var i = 0; i < 64; i++)
        {
            MeasureEmpty();
            MeasurePositive();
        }
        for (var i = 0; i < empty.Length; i++)
        {
            empty[i] = MeasureEmpty();
            positive[i] = MeasurePositive();
        }
        var emptyZero = empty.All(bytes => bytes == 0);
        var positiveVisible = positive.All(bytes => bytes >= 64);
        Write(new
        {
            kind = "controls",
            empty,
            positive,
            emptyZero,
            positiveVisible,
            positivePayloadBytes = 64,
            note = "Each positive interval allocates one escaping new byte[64]; headers are included in raw deltas. No noise subtraction or retry selection."
        });
        return emptyZero && positiveVisible ? 0 : 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureEmpty()
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        Thread.SpinWait(1_000);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasurePositive()
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var value = AllocatePositive();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(value);
        return allocated;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] AllocatePositive() => new byte[64];

    private static int Ordered(string testAssemblyPath)
    {
        // Resolve the already-built test application and its dependencies without
        // adding a ProjectReference or rebuilding/modifying the unit-test binary.
        var resolver = new AssemblyDependencyResolver(testAssemblyPath);
        var testDirectory = Path.GetDirectoryName(testAssemblyPath)!;
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var path = resolver.ResolveAssemblyToPath(name);
            if (path is null)
            {
                var local = Path.Combine(testDirectory, name.Name + ".dll");
                if (File.Exists(local))
                    path = local;
            }
            return path is null ? null : context.LoadFromAssemblyPath(path);
        };
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
        {
            var path = resolver.ResolveUnmanagedDllToPath(name);
            return path is null ? IntPtr.Zero : NativeLibrary.Load(path);
        };
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(testAssemblyPath);
        (string Type, string Method)[] sequence =
        [
            ("PooledAsyncStreamDispatcherSharedSegmentCacheTests", "ArrayPayloadByteBudgetRejectsOversizedSegmentsWithoutChangingStreamCapacity"),
            ("ReadOwnershipPipeReaderLifetimeTests", "SuccessfulSuspensionsShouldNotAllocateAfterWarmup"),
            ("ReadOwnershipPipeReaderLifetimeTests", "RegisteredConsumerSuspensionsShouldNotAllocateAfterWarmup")
        ];
        var failed = 0;
        Write(new
        {
            kind = "ordered-scope",
            assemblyPath = assembly.Location,
            moduleVersionId = assembly.ManifestModule.ModuleVersionId,
            note = "Direct public-method diagnostic in one synchronous driver thread; unchanged method bodies, no TUnit lifecycle hooks. This does not replace a TUnit suite run. Envelope counters include reflection, fixture setup, warmup and assertions; they are not the inner zero-allocation window."
        });
        foreach (var item in sequence)
        {
            var type = assembly.GetType("SharpLink.UnitTests.Runtime." + item.Type, throwOnError: true)!;
            var instance = Activator.CreateInstance(type) ?? throw new InvalidOperationException("Missing test instance.");
            var method = type.GetMethod(item.Method, BindingFlags.Instance | BindingFlags.Public)
                ?? throw new MissingMethodException(type.FullName, item.Method);
            var before = Snapshot();
            Exception? failure = null;
            try
            {
                var result = method.Invoke(instance, null);
                if (result is Task task)
                    task.GetAwaiter().GetResult();
                else if (result is not null)
                    throw new InvalidOperationException("Unexpected return type from diagnostic test method.");
            }
            catch (Exception exception)
            {
                failure = exception is TargetInvocationException { InnerException: not null } invocation
                    ? invocation.InnerException : exception;
                failed++;
            }
            var after = Snapshot();
            Write(new
            {
                kind = "ordered-method",
                test = item.Type + "." + item.Method,
                outcome = failure is null ? "passed" : "failed",
                error = failure?.ToString(),
                envelopeBefore = before,
                envelopeAfter = after
            });
        }
        Write(new { kind = "ordered-complete", methods = sequence.Length, failed });
        return failed == 0 ? 0 : 1;
    }

    private static Envelope Snapshot() => new(
        Environment.CurrentManagedThreadId,
        GC.GetAllocatedBytesForCurrentThread(),
        GC.GetTotalAllocatedBytes(precise: true),
        GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
        GC.GetGCMemoryInfo(GCKind.Background).Index);

    private readonly record struct Envelope(
        int ManagedThread, long ThreadBytes, long ProcessBytes,
        int Gen0, int Gen1, int Gen2, long CompletedBackgroundGcIndex);

    private static void Write<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value));
}
