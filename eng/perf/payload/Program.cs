using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SharpLink.Compression.Zstd;
using SharpLink.Runtime;
using SharpPack;

namespace SharpLink.PayloadBenchmarks;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var assembly = Assembly.GetExecutingAssembly();
        string? configuration = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
        if (configuration != "Release" || Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled)
            throw new InvalidOperationException("Use Release and .NET 10 JIT.");
        if (args.Length < 2 || args[0] is not ("smoke" or "full"))
            throw new ArgumentException("Expected smoke|full output.json [case-or-prefix ...].");
        string path = Path.GetFullPath(args[1]);
        if (File.Exists(path))
            throw new IOException($"Output exists: {path}");

        var startedUtc = DateTimeOffset.UtcNow;
        var cases = Payloads.Create();
        string[] filters = args[2..];
        static bool Matches(Scenario scenario, string filter)
            => scenario.Id == filter || scenario.Id.StartsWith(filter + "/", StringComparison.Ordinal);
        foreach (string filter in filters)
            if (!cases.Any(c => Matches(c, filter)))
                throw new ArgumentException($"Unknown case or prefix: {filter}");

        var rows = new List<object>();
        foreach (var scenario in cases)
        {
            if (filters.Length != 0 && !filters.Any(filter => Matches(scenario, filter)))
                continue;
            Console.WriteLine(scenario.Id);
            rows.Add(await new Measurement(scenario, args[0] == "full").RunAsync());
        }

        var report = new
        {
            schemaVersion = 1, mode = args[0], filters, startedUtc, finishedUtc = DateTimeOffset.UtcNow,
            frequency = Stopwatch.Frequency, concurrency = 1, runtimeProfile = "Balanced",
            allocationScope = "process-managed", compressionProfile = SharpLinkZstdCompressionProvider.Profile,
            environment = new
            {
                configuration, runtime = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                Environment.ProcessorCount, GCSettings.IsServerGC, gcLatency = GCSettings.LatencyMode.ToString(),
                tieredPgo = Environment.GetEnvironmentVariable("DOTNET_TieredPGO"),
                assemblies = new[] { assembly, typeof(SharpLinkRuntimeContext).Assembly,
                    typeof(SharpPackSerializerContext).Assembly, typeof(SharpLinkZstdCompressionProvider).Assembly }
                    .Select(Identify).ToArray()
            },
            cases = rows
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(output, report,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Console.WriteLine($"Wrote {rows.Count} cases to {path}");
    }

    private static object Identify(Assembly assembly)
    {
        using var file = File.OpenRead(assembly.Location);
        return new
        {
            assembly.GetName().Name,
            version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            sha256 = Convert.ToHexString(SHA256.HashData(file))
        };
    }
}
