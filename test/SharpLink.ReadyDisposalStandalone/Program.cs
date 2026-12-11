using System;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.IntegrationTests;

internal static class ReadyDisposalStandalone
{
    private static async Task Main(string[] args)
    {
        if (SharpLinkTelemetry.ServerActivitySource.HasListeners())
            throw new InvalidOperationException("The plain host must have no pre-existing server Activity listener.");
        var test = new RuntimeAssemblyIntegrationTests();
        if (args is not [string row])
            throw new ArgumentException("Exactly one physical receipt case is required.");
        await (row switch
        {
            "ack" => test.RuntimeReadyDisposalReturnsAckLeaseReceiptOnce(),
            "fault" => test.RuntimeReadyProviderFaultKeepsIdentityAndConsumesLeaseReceipt(),
            "uncached" => test.RuntimeReadyUncachedObserverKeepsOriginalDisposalReceipt(),
            _ => throw new ArgumentException($"unknown case {row}")
        });
        Console.WriteLine($"NON_SAMPLED_PHYSICAL_READY_WITNESS {row} PASS");
    }
}