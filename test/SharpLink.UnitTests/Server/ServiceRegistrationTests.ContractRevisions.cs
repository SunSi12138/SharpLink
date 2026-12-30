using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class ServiceRegistrationTests
{
    [Test]
    public void AdditiveRevisionMustPreserveEveryMethodIdAndSignature()
    {
        var first = Method(1, 0xaa);
        var second = Method(2, 0xbb);
        var added = Method(3, 0xcc);
        var primary = new SharpLinkGeneratedContractDescriptor(
            typeof(ServiceRegistrationTests), "Probe", 81, "primary", [first, second],
            static (_, _) => throw new NotSupportedException(), static _ => throw new NotSupportedException());

        Ensure(Preserves(second, added, first), "additions and a different declaration order are allowed");
        Ensure(!Preserves(first, added), "equal method counts cannot hide a missing method");
        Ensure(!Preserves(first, second with { SignatureHash = 0xff }), "an existing signature cannot change");
        Ensure(!Preserves(first, second, added with { SignatureHash = 0 }), "even added methods need a signature");

        bool Preserves(params SharpLinkGeneratedMethodDescriptor[] methods)
            => ServiceRegistration.PreservesMethods(primary, primary with { Fingerprint = "candidate", Methods = methods });

        static SharpLinkGeneratedMethodDescriptor Method(long id, ulong hash)
            => new($"Method{id}", "in", "out", "method", new(81, id, RpcMethodKind.Unary, true, false, false, null))
            { SignatureHash = hash };
    }
}
