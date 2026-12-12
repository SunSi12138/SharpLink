using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace SharpLink.CodecCompatibility;

// Optional same-platform evidence, never a substitute for the six-host desktop gate.
internal static class DesktopRuntimePair
{
#if NET11_0_OR_GREATER
    internal const string FrameworkTag = "net11";
#else
    internal const string FrameworkTag = "net10";
#endif
    internal const string Framework = FrameworkTag + ".0";

#if SHARPLINK_DESKTOP_AOT
    internal const string RuntimeFamily = "NativeAOT";
#else
    internal static string RuntimeFamily => Type.GetType("Mono.Runtime") is null ? "CoreCLR" : "Mono";
#endif

    internal static string[] ExpectedTags(RuntimeManifest machine)
    {
        var prefix = $"{machine.Os}-{machine.ProcessArchitecture}-hosted-desktop-";
        return [prefix + "coreclr-net10", prefix + "coreclr-net11",
                prefix + "nativeaot-net10", prefix + "nativeaot-net11"];
    }

    internal static void ValidateCorpus(string commit, IEnumerable<VerificationEntry> results)
    {
        if (commit.Length != 40 || !commit.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Runtime-pair evidence requires the full SharpLink commit.");

        // Each producer distributes one corpus. A consumer's local bytes can differ (padding).
        foreach (var group in results.GroupBy(static row => (row.Producer, row.Fixture)))
        {
            var hash = group.First().ProducerWireHash;
            if (!IsSha256(hash) || group.Any(row => row.ProducerWireHash != hash || !IsSha256(row.ConsumerLocalWireHash)))
                throw new InvalidOperationException($"Inconsistent wire hashes for {group.Key}.");
        }

        static bool IsSha256(string hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    }

    internal static void Validate(RuntimeManifest runtime)
    {
        CompatibilityPolicy.ValidateServicingIdentity(runtime);
        var rid = runtime.Os switch
        {
            "linux" => "linux",
            "macos" => "osx",
            "windows" => "win",
            _ => throw new InvalidOperationException($"Unexpected desktop platform {runtime.Os}.")
        };
        if (runtime.ExecutionEnvironment != "hosted-desktop"
            || runtime.ProcessArchitecture is not ("x64" or "arm64")
            || runtime.RuntimeIdentifier != $"{rid}-{runtime.ProcessArchitecture}"
            || runtime.PointerSize != 8
            || !runtime.IsLittleEndian
            || !Version.TryParse(runtime.RuntimeVersion, out var version)
            || version.Major is not (10 or 11)
            || runtime.TargetFramework != $"net{version.Major}.0"
            || (runtime.RuntimeFamily, runtime.CompilationMode, runtime.RuntimeFamilySource) is not
                (("CoreCLR", "JIT", "runtime-reflection") or ("NativeAOT", "AOT", "build-runtime-selection")))
        {
            throw new InvalidOperationException($"Inconsistent desktop runtime identity: {runtime.PlatformTag}.");
        }
    }
}

internal static partial class Program
{
    private static void ValidateDesktopIdentitySet(IReadOnlyList<VerificationReport> reports, string[] expectedTags)
    {
        if (reports.Count != expectedTags.Length)
        {
            throw new InvalidOperationException(
                $"Desktop summary requires exactly {expectedTags.Length} consumer reports, found {reports.Count}.");
        }

        AssertExactIdentitySet(
            reports.Select(static report => report.Consumer.PlatformTag),
            expectedTags,
            "desktop consumer identities");

        var expectedFixtureIds = GetExpectedFixtureIds();
        foreach (var report in reports)
        {
            DesktopRuntimePair.Validate(report.Consumer);
            AssertExactIdentitySet(
                report.Results.Select(static result => result.Consumer),
                [report.Consumer.PlatformTag],
                $"result consumer identities for {report.Consumer.PlatformTag}");
            AssertExactIdentitySet(
                report.Results.Select(static result => result.Producer),
                expectedTags,
                $"producer identities for {report.Consumer.PlatformTag}");
            AssertExactResultKeySet(
                report,
                expectedTags,
                expectedFixtureIds,
                $"desktop result keys for {report.Consumer.PlatformTag}");
            ValidateStrictResultSemantics(
                report,
                allowPortableRawRepresentation: false,
                $"desktop result semantics for {report.Consumer.PlatformTag}");
        }

        AssertAggregateResultCount(
            reports,
            expectedTags.Length * expectedTags.Length * expectedFixtureIds.Length,
            "Desktop");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RuntimeManifest))]
[JsonSerializable(typeof(VerificationReport))]
[JsonSerializable(typeof(CompatibilitySummary))]
[JsonSerializable(typeof(Dictionary<string, int>))]
internal partial class DesktopJsonContext : JsonSerializerContext;
