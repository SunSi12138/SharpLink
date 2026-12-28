using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

public static class InterceptorAttributionEvidenceRunner
{
    public static void Run()
    {
        const int iterations = 100_000;

        Measure("InvocationObservation", iterations,
            () => RuntimeHelpers.GetUninitializedObject(typeof(SharpLinkInvocationObservation)));
        Measure("ServerInvocationContext", iterations,
            () => RuntimeHelpers.GetUninitializedObject(typeof(SharpLinkServerInvocationContext)));

        var stage = new Forward();
        Measure("AroundRegistration", iterations, () => SharpLinkInterceptorRegistration.Around(stage));
        Measure("RequestRegistration", iterations, () => SharpLinkInterceptorRegistration.Request(stage));
        Measure("ResponseRegistration", iterations, () => SharpLinkInterceptorRegistration.Response(stage));
    }

    private sealed class Forward : ISharpLinkInterceptor;

    private static void Measure(string name, int iterations, Func<object> factory)
    {
        _ = factory();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        for (var index = 0; index < iterations; index++)
            _ = factory();
        var elapsed = Stopwatch.GetElapsedTime(started);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Console.WriteLine(
            $"[InterceptorAttribution] case={name} iterations={iterations} " +
            $"nsPerOp={(elapsed.TotalNanoseconds / iterations):F2} " +
            $"allocatedPerOp={(allocated / (double)iterations):F3}");
    }
}
