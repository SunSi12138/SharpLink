using System.Linq;

namespace SharpLink.UnitTests;

internal static class TaskFaultAssert
{
    internal static async Task ObservedAsync(Exception fault, Func<Exception, Task> exercise)
    {
        var unobserved = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.InnerExceptions.Any(error => ReferenceEquals(error, fault)))
                Interlocked.Increment(ref unobserved);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await exercise(fault);
            // A different worker can resume before the completing stack has unwound.
            // Give that stack a chance to release its last reference before each GC.
            for (var i = 0; i < 4; i++)
            {
                await Task.Delay(20);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (Volatile.Read(ref unobserved) != 0)
                    throw new Exception($"Unobserved secondary task fault: {fault.Message}");
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }
}
