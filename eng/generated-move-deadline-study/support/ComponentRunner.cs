using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static class ComponentRunner
{
    private sealed record Case(MethodInfo Method, object?[] Arguments, string Id);
    private sealed record CaseResult(string Id, object?[] Arguments, string Status, double Milliseconds, string? Exception);

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || !int.TryParse(args[1], out var expectedCases))
            throw new ArgumentException("usage: ComponentValidation.dll results.json expected-case-count");

        var start = DateTimeOffset.UtcNow;
        var cases = Assembly.GetExecutingAssembly().GetTypes()
            .Where(type => type.Namespace == "SharpLink.UnitTests.Runtime")
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(method => method.GetCustomAttribute<TestAttribute>() is not null)
                .OrderBy(method => method.MetadataToken)
                .SelectMany(method =>
                {
                    var rows = method.GetCustomAttributes<ArgumentsAttribute>().Select(row => row.Values).ToArray();
                    if (rows.Length == 0)
                        rows = new[] { Array.Empty<object?>() };
                    return rows.Select((row, index) => new Case(method, row, $"{type.FullName}.{method.Name}[{index}]"));
                }))
            .ToArray();

        var results = new List<CaseResult>();
        var aborted = false;
        foreach (var testCase in cases)
        {
            if (aborted)
            {
                results.Add(new(testCase.Id, testCase.Arguments, "NOT_RUN", 0,
                    "A preceding component test exceeded the outer watchdog; execution stopped to avoid contamination."));
                continue;
            }

            var elapsed = Stopwatch.StartNew();
            Exception? failure = null;
            try
            {
                var instance = Activator.CreateInstance(testCase.Method.DeclaringType!);
                var invocation = testCase.Method.Invoke(instance, testCase.Arguments);
                var completion = invocation switch
                {
                    Task task => task,
                    ValueTask valueTask => valueTask.AsTask(),
                    null => Task.CompletedTask,
                    _ => throw new InvalidOperationException("unsupported test return type")
                };
                try
                {
                    await completion.WaitAsync(TimeSpan.FromSeconds(20));
                }
                catch (TimeoutException) when (!completion.IsCompleted)
                {
                    aborted = true;
                    throw;
                }
            }
            catch (TargetInvocationException exception)
            {
                failure = exception.InnerException ?? exception;
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            elapsed.Stop();
            var status = failure is null ? "PASS" : "FAIL";
            results.Add(new(testCase.Id, testCase.Arguments, status, elapsed.Elapsed.TotalMilliseconds, failure?.ToString()));
            Console.WriteLine($"{status} {testCase.Id} ({elapsed.Elapsed.TotalMilliseconds:F3} ms)");
        }

        var report = new
        {
            schemaVersion = 1,
            validationKind = "restricted-source-component-harness",
            stockTUnitExecution = false,
            notice = "Original repository test methods and assertions were compiled directly with small discovery-only attribute stubs. This is not the repository build, TUnit runner, analyzer, integration, TCP, or CI qualification.",
            startedUtc = start,
            completedUtc = DateTimeOffset.UtcNow,
            runtime = new
            {
                framework = RuntimeInformation.FrameworkDescription,
                runtimeVersion = Environment.Version.ToString(),
                os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                serverGC = GCSettings.IsServerGC,
                processorCount = Environment.ProcessorCount
            },
            expectedCaseCount = expectedCases,
            discoveredCaseCount = cases.Length,
            discoveryMatched = cases.Length == expectedCases && cases.Length > 0,
            passed = results.Count(result => result.Status == "PASS"),
            failed = results.Count(result => result.Status == "FAIL"),
            notRun = results.Count(result => result.Status == "NOT_RUN"),
            cases = results
        };
        await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return report.discoveryMatched && report.failed == 0 && report.notRun == 0 ? 0 : 1;
    }
}
