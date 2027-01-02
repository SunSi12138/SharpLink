using SharpLink.Client;
using SharpLink.ReferenceRooting.PackageContracts;

namespace SharpLink.ReferenceRooting.PackageClient;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 1)
            throw new ArgumentException("Expected one shared-memory name.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseSharedMemory(args[0])
            .Build();
        var proxy = client.CreateProxy<IReferencedPackageService>();
        await client.ConnectAsync(timeout.Token);
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), timeout.Token);
        var result = await proxy.Service.IdentifyAsync(41);
        if (!string.Equals(result, "package-service:42", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unexpected referenced package service result '{result}'.");

        await ProjectionProbe.RunAsync(client, timeout.Token);
        Console.WriteLine("PACKAGE_REFERENCE_ROOTING_PASS");
        return 0;
    }
}
