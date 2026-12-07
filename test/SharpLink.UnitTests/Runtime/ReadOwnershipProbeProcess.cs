using System.Diagnostics;

namespace SharpLink.UnitTests.Runtime;

/// <summary>Runs one read-ownership probe outside the suite's process and verifies its receipt.</summary>
internal static class ReadOwnershipProbeProcess
{
    internal static async Task RequireAsync(string filter, string modeVariable, string scenario,
        string successLine, string? failureMarker, CancellationToken cancellationToken,
        bool isolateAllocationCounter = false)
    {
        var start = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? throw new InvalidOperationException("No process executable path."),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(ReadOwnershipProbeProcess).Assembly.Location);
        start.ArgumentList.Add("--treenode-filter");
        start.ArgumentList.Add(filter);
        start.Environment[modeVariable] = scenario;

        // A child probe is not a second client of the parent's one-shot dotnet-trace
        // startup port. Keep ordinary runtime diagnostics enabled in both processes.
        start.Environment.Remove("DOTNET_DiagnosticPorts");
        start.Environment.Remove("COMPlus_DiagnosticPorts");
        start.Environment.Remove("DOTNET_DefaultDiagnosticPortSuspend");
        start.Environment.Remove("COMPlus_DefaultDiagnosticPortSuspend");
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        start.Environment["COMPlus_DbgEnableMiniDump"] = "0";

        // The exact-byte fixtures assert a collection-free window. Prevent the
        // test host from running background GC at all, without changing other
        // tests, production runtime configuration, or the assertion.
        if (isolateAllocationCounter)
        {
            start.Environment.Remove("COMPlus_gcConcurrent");
            start.Environment["DOTNET_gcConcurrent"] = "0";
        }

        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start read-ownership probe.");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var timedOut = false;
        try
        {
            await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            timedOut = true;
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().ConfigureAwait(false);
            }
        }

        var output = await stdout.ConfigureAwait(false);
        var errors = await stderr.ConfigureAwait(false);
        if (timedOut || child.ExitCode != 0 || !ContainsLine(output, successLine) ||
            (failureMarker is not null && output.Contains(failureMarker, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"Read-ownership probe '{scenario}' failed (timeout={timedOut}, exit={child.ExitCode}).\nstdout:\n{output}\nstderr:\n{errors}");
        }
    }

    internal static void WriteLine(string line)
    {
        // TUnit may capture Console.Out in the child. Write the protocol directly.
        using var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        output.WriteLine(line);
    }

    private static bool ContainsLine(string output, string expected)
    {
        using var lines = new StringReader(output);
        while (lines.ReadLine() is { } line)
        {
            if (string.Equals(line, expected, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
