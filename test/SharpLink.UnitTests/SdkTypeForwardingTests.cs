namespace SharpLink.UnitTests;

public class SdkTypeForwardingTests
{
    private static readonly string[] PublishedContractTypes =
    [
        "SharpLink.Sdk.IdempotentAttribute",
        "SharpLink.Sdk.IService",
        "SharpLink.Sdk.NonCancellableAttribute",
        "SharpLink.Sdk.OnewayAttribute",
        "SharpLink.Sdk.RpcCodecAdapterAttribute",
        "SharpLink.Sdk.RpcCodecAdapterRegistrationAttribute",
        "SharpLink.Sdk.RpcCodecRouteAttribute",
        "SharpLink.Sdk.RpcCodecScope",
        "SharpLink.Sdk.RpcContractAttribute",
        "SharpLink.Sdk.RpcIgnoreAttribute",
        "SharpLink.Sdk.RpcMemberAttribute",
        "SharpLink.Sdk.RpcRequiredAttribute",
        "SharpLink.Sdk.RpcSerializableAttribute",
        "SharpLink.Sdk.RpcServiceAttribute",
        "SharpLink.Sdk.RpcUnionCaseAttribute",
        "SharpLink.Sdk.SharpLinkClusterContractAssemblyAttribute",
        "SharpLink.Sdk.SharpLinkMetadata",
        "SharpLink.Sdk.SharpLinkRpcContractsAttribute",
        "SharpLink.Sdk.SharpLinkServiceLifetime",
        "SharpLink.Sdk.TimeoutAttribute"
    ];

    [Test]
    public void SdkMustNotForwardAndContractTypesMustRemainInAbstractions()
    {
        var sdkAssembly = System.Reflection.Assembly.Load("SharpLink.Sdk");
        var abstractions = typeof(SharpLink.Sdk.IService).Assembly;
        Ensure(abstractions.GetName().Name == "SharpLink.Abstractions",
            "Contract types must remain defined by Abstractions.");
        Ensure(sdkAssembly.GetForwardedTypes().Length == 0,
            "3.0 retires the legacy SDK assembly identity for contract types.");

        foreach (var typeName in PublishedContractTypes)
        {
            Ensure(abstractions.GetType(typeName, throwOnError: false)?.Assembly == abstractions,
                $"{typeName} must still be defined by SharpLink.Abstractions.");
            Ensure(sdkAssembly.GetType(typeName, throwOnError: false) is null,
                $"{typeName} must no longer resolve by its legacy SDK assembly identity.");
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
