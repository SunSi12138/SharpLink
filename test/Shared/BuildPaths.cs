using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace SharpLink;

// Test-only metadata lets external outputs find both the original checkout and
// sibling projects, even when a test host changes the working directory.
internal static class BuildPaths
{
    private static string? Metadata(string key) => typeof(BuildPaths).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().SingleOrDefault(item => item.Key == key)?.Value;

    internal static string SourceRoot()
    {
        var directory = new DirectoryInfo(Metadata("SharpLinkSourceRoot") ?? AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Sharplink.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("SharpLink workspace root was not found.");
    }

    internal static string Output(string project, string area = "test")
    {
        var configuration = typeof(BuildPaths).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration
            ?? throw new InvalidOperationException("Missing test configuration.");
        var root = Metadata("SharpLinkOutputRoot");
        var directory = root is null
            ? Path.Combine(SourceRoot(), area, project, "bin")
            : Path.Combine(root, area, project, project + ".csproj");
        return Path.Combine(directory, configuration, "net10.0");
    }
}
