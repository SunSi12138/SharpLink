using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SharpLink.UnitTests.Abstractions;

public class RpcMethodDescriptorTests
{
    [Test]
    public async Task GeneratedMethodDescriptorShouldUseInvocationAsTheOnlySourceOfMethodFacts()
    {
        var invocation = new RpcMethodDescriptor(11, 22, RpcMethodKind.Unary, true, false, true, TimeSpan.FromTicks(-17))
        {
            SupportsCancellation = true
        };
        var original = new SharpLinkGeneratedMethodDescriptor("Call", "request", "response", "fingerprint", invocation);
        var adjusted = original with
        {
            Invocation = original.Invocation with { MethodId = 23, Kind = RpcMethodKind.OneWay, SupportsCancellation = false }
        };
        var (name, request, response, fingerprint, adjustedInvocation) = adjusted;

        await Assert.That(original.Invocation).IsEqualTo(invocation);
        await Assert.That(original.MethodId).IsEqualTo(22L);
        await Assert.That(original.Kind).IsEqualTo(RpcMethodKind.Unary);
        await Assert.That(original.SupportsCancellation).IsTrue();
        await Assert.That(adjusted.MethodId).IsEqualTo(23L);
        await Assert.That(adjusted.Kind).IsEqualTo(RpcMethodKind.OneWay);
        await Assert.That(adjusted.SupportsCancellation).IsFalse();
        await Assert.That(adjustedInvocation).IsEqualTo(adjusted.Invocation);
        await Assert.That(adjustedInvocation.MethodTimeout).IsEqualTo(TimeSpan.FromTicks(-17));
        await Assert.That((name, request, response, fingerprint))
            .IsEqualTo((original.Name, original.RequestSchema, original.ResponseSchema, original.Fingerprint));
        await Assert.That(adjusted == original).IsFalse();
        await Assert.That(adjusted == new SharpLinkGeneratedMethodDescriptor(name, request, response, fingerprint, adjustedInvocation)).IsTrue();
    }

    [Test]
    public async Task NamedPropertiesShouldReportEveryFlagAndKeepTheDescriptorPacked()
    {
        var timeout = TimeSpan.FromSeconds(3);
        var descriptor = new RpcMethodDescriptor(
            11,
            22,
            RpcMethodKind.DuplexStreaming,
            HasResponsePayload: true,
            HasClientStreams: true,
            HasMethodTimeout: true,
            MethodTimeout: timeout,
            IsIdempotent: true,
            ClientStreamCount: 2,
            ResponseNullable: true)
        {
            SupportsCancellation = true
        };

        var changed = descriptor with { ResponseNullable = false, HasClientStreams = false };

        await Assert.That(Unsafe.SizeOf<RpcMethodDescriptor>()).IsEqualTo(32);
        await Assert.That(Marshal.SizeOf<RpcMethodDescriptor>()).IsEqualTo(32);
        await Assert.That(descriptor.ContractId).IsEqualTo(11L);
        await Assert.That(descriptor.MethodId).IsEqualTo(22L);
        await Assert.That(descriptor.Kind).IsEqualTo(RpcMethodKind.DuplexStreaming);
        await Assert.That(descriptor.HasResponsePayload).IsTrue();
        await Assert.That(descriptor.HasClientStreams).IsTrue();
        await Assert.That(descriptor.HasMethodTimeout).IsTrue();
        await Assert.That(descriptor.IsIdempotent).IsTrue();
        await Assert.That(descriptor.ResponseNullable).IsTrue();
        await Assert.That(descriptor.SupportsCancellation).IsTrue();
        await Assert.That(descriptor.MethodTimeout).IsEqualTo(timeout);
        await Assert.That(descriptor.ClientStreamCount).IsEqualTo(2);
        await Assert.That(changed.ResponseNullable || changed.HasClientStreams).IsFalse();
        await Assert.That(changed.SupportsCancellation).IsTrue();
        await Assert.That(descriptor == (descriptor with { SupportsCancellation = false })).IsFalse();
        await Assert.That(RuntimeHelpers.IsReferenceOrContainsReferences<RpcMethodDescriptor>()).IsFalse();
        await Assert.That(changed.MethodTimeout).IsEqualTo(timeout);
        await Assert.That(changed.HasResponsePayload && changed.HasMethodTimeout && changed.IsIdempotent).IsTrue();
    }

    [Test]
    public async Task CombinedWithFlagUpdatesMustPreserveNonNullMethodTimeout()
    {
        foreach (var timeout in new[] { TimeSpan.FromSeconds(3), TimeSpan.FromTicks(-42) })
        {
            var original = new RpcMethodDescriptor(
                11, 22, RpcMethodKind.DuplexStreaming,
                HasResponsePayload: true,
                HasClientStreams: true,
                HasMethodTimeout: true,
                MethodTimeout: timeout,
                IsIdempotent: true,
                ClientStreamCount: 2,
                ResponseNullable: true);

            var updated = original with
            {
                HasResponsePayload = false,
                HasClientStreams = false,
                HasMethodTimeout = false,
                IsIdempotent = false,
                ResponseNullable = false
            };

            await Assert.That(updated.MethodTimeout).IsEqualTo(timeout);
            await Assert.That(updated.MethodTimeout.HasValue).IsTrue();
            await Assert.That(updated.HasResponsePayload || updated.HasClientStreams
                || updated.HasMethodTimeout || updated.IsIdempotent || updated.ResponseNullable).IsFalse();
            await Assert.That(original.MethodTimeout).IsEqualTo(timeout);

            var restored = updated with
            {
                HasResponsePayload = true,
                HasClientStreams = true,
                HasMethodTimeout = true,
                IsIdempotent = true,
                ResponseNullable = true
            };

            await Assert.That(restored.MethodTimeout).IsEqualTo(timeout);
            await Assert.That(restored).IsEqualTo(original);
        }
    }

    [Test]
    public async Task DefaultDescriptorMustHaveNoMethodTimeout()
    {
        var descriptor = default(RpcMethodDescriptor);

        await Assert.That(descriptor.MethodTimeout.HasValue).IsFalse();
        await Assert.That(descriptor with { MethodTimeout = null }).IsEqualTo(descriptor);
        await Assert.That((descriptor with { MethodTimeout = TimeSpan.Zero }).MethodTimeout)
            .IsEqualTo(TimeSpan.Zero);
        await Assert.That(descriptor != (descriptor with { MethodTimeout = TimeSpan.Zero })).IsTrue();
    }

    [Test]
    public async Task MethodTimeoutMustRoundTripAllNullableValuesAndPreserveRecordEquality()
    {
        static RpcMethodDescriptor Create(TimeSpan? timeout) => new(
            11, 22, RpcMethodKind.DuplexStreaming,
            HasResponsePayload: true,
            HasClientStreams: true,
            HasMethodTimeout: true,
            MethodTimeout: timeout,
            IsIdempotent: true,
            ClientStreamCount: 2,
            ResponseNullable: true);

        var withoutValue = Create(null);
        TimeSpan?[] timeouts =
        [
            null,
            TimeSpan.Zero,
            TimeSpan.FromTicks(-1),
            TimeSpan.FromTicks(-42),
            TimeSpan.FromSeconds(3),
            TimeSpan.MinValue,
            TimeSpan.MaxValue
        ];

        foreach (var timeout in timeouts)
        {
            var constructed = Create(timeout);
            var copied = withoutValue with { MethodTimeout = timeout };

            await Assert.That(constructed.MethodTimeout).IsEqualTo(timeout);
            await Assert.That(copied.MethodTimeout).IsEqualTo(timeout);
            await Assert.That(constructed).IsEqualTo(copied);
            await Assert.That(constructed.GetHashCode()).IsEqualTo(copied.GetHashCode());
            await Assert.That(copied.HasMethodTimeout).IsTrue();
            await Assert.That(copied.HasResponsePayload && copied.HasClientStreams
                && copied.IsIdempotent && copied.ResponseNullable).IsTrue();
        }

        var zero = Create(TimeSpan.Zero);
        var negative = Create(TimeSpan.FromTicks(-1));
        var positive = Create(TimeSpan.FromSeconds(3));

        await Assert.That(withoutValue != zero).IsTrue();
        await Assert.That(withoutValue != negative).IsTrue();
        await Assert.That(zero != negative).IsTrue();
        await Assert.That(negative != positive).IsTrue();
        await Assert.That(negative with { MethodTimeout = null }).IsEqualTo(withoutValue);
    }
}
