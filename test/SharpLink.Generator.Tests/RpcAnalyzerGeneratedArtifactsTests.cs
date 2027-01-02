using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{

    [Test]
    public Task OnlyAcknowledgedUnaryValueTaskUsesPooledByteBridge()
    {
        const string ackMethod = "    ValueTask __AwaitUnaryAcknowledgement(int __AwaitUnaryAcknowledgement, CancellationToken token);";
        const string contract = """
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Sdk;
[RpcContract]
public interface IShapes : IService
{
    // ACK_METHOD
    Task Confirm(CancellationToken token);
    ValueTask<byte> Echo(CancellationToken token);
    ValueTask Upload(IAsyncEnumerable<byte> data, CancellationToken token);
    [Oneway] ValueTask Send(CancellationToken token);
}
""";
        var reference = RealAbstractionsCompilationReference.Create();
        var source = contract.Replace("    // ACK_METHOD", ackMethod, StringComparison.Ordinal);
        EnsureGeneratorOutputCompiles(source, reference);
        var generated = RunGeneratorAndGetSources(source, reference);
        var proxy = generated.Single(text => text.Contains("private sealed class __Proxy_", StringComparison.Ordinal));
        var invocations = proxy.Split('\n').Where(static line => line.Contains("return ", StringComparison.Ordinal)).ToArray();
        Ensure(invocations.Length == 6 &&
               invocations.Count(line => line.Contains("ValueTask.FromException(", StringComparison.Ordinal) &&
                                        line.Contains("ArgumentNullException", StringComparison.Ordinal)) == 1 &&
               invocations.Count(line => line.Contains(".__AwaitUnaryAcknowledgement(", StringComparison.Ordinal) &&
                                        line.Contains(".InvokeUnaryAsync(", StringComparison.Ordinal)) == 1 &&
               invocations.Count(line => line.Contains(".InvokeUnaryAsync(", StringComparison.Ordinal) &&
                                        line.Contains(".AsVoid().AsTask()", StringComparison.Ordinal)) == 1 &&
               invocations.Count(line => line.Contains(".InvokeClientStreamingAsync(", StringComparison.Ordinal) &&
                                        line.Contains(".AsVoid();", StringComparison.Ordinal)) == 1 &&
               invocations.Any(line => line.Contains(".InvokeOneWayAsync(", StringComparison.Ordinal) &&
                                       !line.Contains("AsVoid", StringComparison.Ordinal)) &&
               invocations.Any(line => line.Contains("return _channel.InvokeUnaryAsync(", StringComparison.Ordinal) &&
                                       !line.Contains("AsVoid", StringComparison.Ordinal)),
            "pool only acknowledged unary ValueTask; Task, typed unary, one-way and streaming keep their own bridges");

        var manifest = generated.Single(text => text.Contains("public const string CompileTimeDescriptor", StringComparison.Ordinal));
        Ensure(CountOccurrences(manifest, "PoolingAsyncValueTaskMethodBuilder") == 1 &&
               manifest.Contains(".IsCollectible;", StringComparison.Ordinal) &&
               manifest.Contains("__collectibleAckOwner ? global::SharpLink.Abstractions.Generated.RpcInvocationExtensions.AsVoid(pending)", StringComparison.Ordinal),
            "emit one private pooled state machine, with the ordinary adapter for collectible manifests");
        var manifestWithoutAck = RunGeneratorAndGetSources(contract, reference)
            .Single(text => text.Contains("public const string CompileTimeDescriptor", StringComparison.Ordinal));
        Ensure(!manifestWithoutAck.Contains("PoolingAsyncValueTaskMethodBuilder", StringComparison.Ordinal),
            "manifests without an eligible acknowledgement must not emit the pooled ACK bridge");
        return Task.CompletedTask;
    }

    [Test]
    public Task StreamWritersShouldBindFrameworkTypesInsideTheContractNamespace()
    {
        const string source = """
            using System.Collections.Generic;
            using SharpLink.Sdk;
            namespace Consumer;
            public sealed class Task { }
            public sealed class ValueTask { }
            public sealed class CancellationToken { }
            public interface IRpcClientStreamSink { }

            [RpcContract]
            public interface IUploads : IService
            {
                global::System.Threading.Tasks.ValueTask<int> UploadSingle(
                    IAsyncEnumerable<int> input, global::System.Threading.CancellationToken token);
                global::System.Threading.Tasks.ValueTask<int> Upload(
                    IAsyncEnumerable<int> left, IAsyncEnumerable<int> right, global::System.Threading.CancellationToken token);
            }
            """;
        EnsureGeneratorOutputCompiles(source, RealAbstractionsCompilationReference.Create());
        return Task.CompletedTask;
    }

    [Test]
    public Task GeneratedManifestShouldUseContractReceiverAndAbstractionsOnlyServerBridge()
    {
        var source = BuildSource("""
[SharpLink.Sdk.RpcSerializable]
public sealed class Payload
{
    public string Value { get; set; } = string.Empty;
}

[SharpLink.Sdk.RpcContract]
public interface IAbi4Service : SharpLink.Sdk.IService
{
    ValueTask<Payload> Unary(Payload value);

    [SharpLink.Sdk.Oneway]
    ValueTask Notify(IAsyncEnumerable<Payload> values);

    ValueTask<int> Upload(
        IAsyncEnumerable<Payload> values,
        IAsyncEnumerable<Payload> extra,
        CancellationToken cancellationToken);

    IAsyncEnumerable<Payload> Download(int count, CancellationToken cancellationToken);

    IAsyncEnumerable<Payload> Duplex(
        IAsyncEnumerable<Payload> values,
        CancellationToken cancellationToken);
}
""");

        var generated = RunGeneratorAndGetSources(source);
        var stub = generated.Single(text => text.Contains(
            "private sealed class __Stub_",
            StringComparison.Ordinal));
        var proxy = generated.Single(text => text.Contains(
            "private sealed class __Proxy_",
            StringComparison.Ordinal));
        var manifest = generated.Single(text =>
            text.Contains("ISharpLinkGeneratedAssemblyManifest", StringComparison.Ordinal));
        var allGenerated = string.Join("\n", generated);

        Ensure(manifest.Contains("public int ApiVersion => 7;", StringComparison.Ordinal) &&
               manifest.Contains("public int ProtocolVersion => 4;", StringComparison.Ordinal),
            "the Generator must own literal API 7 / Protocol 4 stamps");
        Ensure(manifest.Contains("SharpLinkGeneratedAssemblyManifestAttribute(", StringComparison.Ordinal) &&
               manifest.Contains(", 7, 4,", StringComparison.Ordinal) &&
               manifest.Contains("sharplink-5.0-api7-protocol4-schema-v1\", 1)]", StringComparison.Ordinal),
            "the manifest locator must describe the API, Protocol, and exact ABI identity before materialization");
        Ensure(!manifest.Contains("SharpLinkGeneratedManifestVersions", StringComparison.Ordinal),
            "producer stamps must not read consumer-owned Runtime constants");
        Ensure(stub.Contains("IRpcGeneratedServerBridge bridge", StringComparison.Ordinal),
            "API 7 stubs must depend on the whole-stream server bridge");
        Ensure(stub.Contains("IBufferWriter<byte> output", StringComparison.Ordinal),
            "response payload output must be narrowed to IBufferWriter<byte>");
        Ensure(stub.Contains("internal __Stub_", StringComparison.Ordinal) &&
               stub.Contains("IRpcCodecProvider codecs)", StringComparison.Ordinal),
            "server codecs must be resolved when the Stub is constructed");
        Ensure(stub.Contains("bridge.CreateInboundStream", StringComparison.Ordinal) &&
               stub.Contains("bridge.PumpOutboundStreamAsync", StringComparison.Ordinal),
            "inbound and outbound stream lifecycles must be delegated to Runtime");
        const string entryGuard = "bridge.EnsureUserCodeEntry(requestId);";
        var stubSyntax = CSharpSyntaxTree.ParseText(stub).GetRoot();
        var dispatchMethods = stubSyntax.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => method.Identifier.ValueText.StartsWith("__Invoke_", StringComparison.Ordinal)).ToArray();
        Ensure(dispatchMethods.Length == 5 &&
               dispatchMethods.All(method => CountOccurrences(method.Body!.ToString(), entryGuard) == 1),
            "all five call shapes use the same server entry guard");
        var continuations = stubSyntax.DescendantNodes().OfType<StructDeclarationSyntax>()
            .Where(type => type.Identifier.ValueText.StartsWith("__UnaryTerminal_", StringComparison.Ordinal))
            .Select(type => type.ToString()).ToArray();
        Ensure(continuations.Length == 5 && CountOccurrences(stub, entryGuard) == 10 &&
               continuations.All(terminal =>
               {
                   var reentry = terminal.IndexOf(entryGuard, StringComparison.Ordinal);
                   var deadline = terminal.IndexOf("deadline.ThrowIfExpired();", StringComparison.Ordinal);
                   return reentry >= 0 && deadline > reentry &&
                          terminal.IndexOf("impl.", StringComparison.Ordinal) > deadline;
               }),
            "each typed continuation rechecks entry and deadline before calling user code");
        // Upload, Duplex and OneWay each have both a direct and an
        // intercepted path. No route may be typed before the chain proceeds.
        const string createInput = "bridge.CreateInboundStream(";
        var inputDispatches = dispatchMethods.Select(method => method.Body!.ToString())
            .Where(body => body.Contains(createInput, StringComparison.Ordinal)).ToArray();
        Ensure(inputDispatches.Length == 3 && inputDispatches.All(body =>
        {
            var chain = body.IndexOf("__unary.InvokeUnary<", StringComparison.Ordinal);
            return chain >= 0 && chain < body.IndexOf(createInput, StringComparison.Ordinal);
        }), "interceptors must be able to short-circuit before input activation");
        var inputTerminals = continuations.Where(body => body.Contains(createInput, StringComparison.Ordinal)).ToArray();
        Ensure(inputTerminals.Length == 3 && inputTerminals.Sum(body => CountOccurrences(body, createInput)) == 4 &&
               inputTerminals.All(body =>
               {
                   var firstInput = body.IndexOf(createInput, StringComparison.Ordinal);
                   var lastInput = body.LastIndexOf(createInput, StringComparison.Ordinal);
                   var afterReplay = body.IndexOf("bridge.EnsureUserCodeEntry(", lastInput, StringComparison.Ordinal);
                   return body.IndexOf(entryGuard, StringComparison.Ordinal) < firstInput &&
                          afterReplay > lastInput && afterReplay < body.IndexOf("impl.", StringComparison.Ordinal);
               }), "each intercepted input needs one activation between the entry and post-replay cancellation checks");
        var lastUploadRoute = stub.IndexOf("bridge.CreateInboundStream(requestId, (ushort)2,", StringComparison.Ordinal);
        var accepted = lastUploadRoute < 0
            ? -1
            : stub.IndexOf("bridge.EnsureUserCodeEntry(requestId);", lastUploadRoute, StringComparison.Ordinal);
        Ensure(accepted >= 0 && accepted < stub.IndexOf("impl.Upload(", accepted, StringComparison.Ordinal),
            "multi-input entry must follow the last typed route and precede calling the handler");
        foreach (var forbidden in new[]
                 {
                     "SharpLink.Runtime", "IRpcSession", "RuntimeContext",
                     "PooledAsyncStreamDispatcher", "RpcSessionExtensions"
                 })
        {
            Ensure(!stub.Contains(forbidden, StringComparison.Ordinal),
                $"API 7 Stub leaked forbidden Runtime ABI token '{forbidden}'");
        }
        Ensure(proxy.Contains("private readonly IRpcContractChannel", StringComparison.Ordinal) &&
               manifest.Contains("(IRpcContractChannel channel, IRpcCodecProvider codecs)", StringComparison.Ordinal) &&
               !allGenerated.Contains("IRpcChannel", StringComparison.Ordinal),
            "the generated proxy and manifest factory must use only the contract receiver");
        Ensure(!proxy.Contains("using SharpLink.Runtime;", StringComparison.Ordinal),
            "generated Proxy must not acquire a Runtime AssemblyRef through an unused import");
        Ensure(!allGenerated.Contains("SharpLink.Runtime", StringComparison.Ordinal),
            "no generated API 7 source may reference SharpLink.Runtime");
        return Task.CompletedTask;
    }

    [Test]
    public Task GeneratedProxyAndStubShouldBePrivateNestedImplementationTypes()
    {
        var source = BuildSource("""
[SharpLink.Sdk.RpcContract]
public interface IPrivateNestedService : SharpLink.Sdk.IService
{
    ValueTask<int> Echo(int value, CancellationToken cancellationToken);
}
""");

        var generated = string.Join("\n", RunGeneratorAndGetSources(source));
        Ensure(generated.Contains("private sealed class __Proxy_", StringComparison.Ordinal),
            "generated Proxy must be a private nested implementation type");
        Ensure(generated.Contains("private sealed class __Stub_", StringComparison.Ordinal),
            "generated Stub must be a private nested implementation type");
        Ensure(CountOccurrences(generated, "public sealed class IPrivateNestedService_Proxy") == 0 &&
               CountOccurrences(generated, "public sealed class IPrivateNestedService_Stub") == 0,
            "generated Proxy/Stub must not be public top-level contract types");
        Ensure(generated.Contains("static (channel, codecs) => __CreateProxy_", StringComparison.Ordinal) &&
               generated.Contains("static codecs => __CreateStub_", StringComparison.Ordinal),
            "the manifest must use private static factories to instantiate nested artifacts");
        return Task.CompletedTask;
    }

    [Test]
    public Task GeneratedStubSizeFieldsShouldRemainUniqueForSanitizedEnumNames()
    {
        var source = BuildSource("""
namespace A
{
    public static class B_C
    {
        public enum State : short { None }
    }
}

namespace A_B
{
    public static class C
    {
        public enum State : short { None }
    }
}

[SharpLink.Sdk.RpcContract]
public interface IEnumCollisionContract : SharpLink.Sdk.IService
{
    ValueTask<int> Resolve(
        A.B_C.State first,
        A_B.C.State second,
        CancellationToken cancellationToken);
}
""");

        var sizeFields = string.Join("\n", RunGeneratorAndGetSources(source))
            .Split('\n')
            .Select(static line => line.Trim())
            .Where(static line => line.StartsWith(
                "private static readonly int __size_type_", StringComparison.Ordinal))
            .Select(static line => line[..line.IndexOf(" =", StringComparison.Ordinal)])
            .ToArray();
        Ensure(sizeFields.Length == 2, "both enum sizes must be cached by the generated Stub");
        Ensure(sizeFields.Distinct(StringComparer.Ordinal).Count() == sizeFields.Length,
            "distinct enum types must not emit duplicate generated size fields");
        return Task.CompletedTask;
    }

    [Test]
    public Task ProxyShouldUseFiveInvokerShapesWithoutCapturedPayloadDelegate()
    {
        var source = BuildSource("""
[SharpLink.Sdk.RpcContract]
public interface IHelloService : SharpLink.Sdk.IService
{
    ValueTask<int> Unary(int value);
    [SharpLink.Sdk.Oneway]
    ValueTask Notify(string value);
    ValueTask<int> Upload(IAsyncEnumerable<int> values);
    ValueTask<int> Merge(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right);
    IAsyncEnumerable<int> Download(int count);
    IAsyncEnumerable<int> Duplex(IAsyncEnumerable<int> values);
}

[SharpLink.Sdk.RpcService]
public sealed class HelloService : IHelloService
{
    public ValueTask<int> Unary(int value) => throw new NotImplementedException();
    public ValueTask Notify(string value) => throw new NotImplementedException();
    public ValueTask<int> Upload(IAsyncEnumerable<int> values) => throw new NotImplementedException();
    public ValueTask<int> Merge(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right) => throw new NotImplementedException();
    public IAsyncEnumerable<int> Download(int count) => throw new NotImplementedException();
    public IAsyncEnumerable<int> Duplex(IAsyncEnumerable<int> values) => throw new NotImplementedException();
}
""");

        var generated = RunGeneratorAndGetSources(source);
        var allGenerated = string.Join("\n", generated);
        var stub = generated.Single(static text => text.Contains("private sealed class __Stub_"));
        var manifest = generated.Single(static text => text.Contains("ISharpLinkGeneratedAssemblyManifest", StringComparison.Ordinal));
        Ensure(CountOccurrences(manifest, "new RpcMethodDescriptor(") == 6,
            "the manifest supplies invocation facts for normal manual selection without creating a server stub");
        var firstBody = stub.IndexOf("private ValueTask __Invoke_", StringComparison.Ordinal);
        Ensure(firstBody >= 0 && CountOccurrences(stub, "private ValueTask __Invoke_") == 6 &&
               CountOccurrences(stub, "method = new(new RpcMethodDescriptor(") == 6,
            "cold prepared entries and typed execution bodies must be one-to-one");
        Ensure(!stub[firstBody..].Contains("methodHash", StringComparison.Ordinal) &&
               !stub[firstBody..].Contains("TryPrepareMethod", StringComparison.Ordinal),
            "typed execution bodies never select a method again");
        var outputPumps = CSharpSyntaxTree.ParseText(stub).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression.ToString() is "bridge.PumpOutboundStreamAsync" or "entryDeadline.PumpInterceptedOutputAsync")
            .ToArray();
        Ensure(CountOccurrences(stub, "in RpcMethodDescriptor method") == 6 &&
               outputPumps.Length == 4 && outputPumps.All(call => call.Expression.ToString() == "bridge.PumpOutboundStreamAsync"
                   ? call.ArgumentList.Arguments[^3].ToString() == "method" &&
                     call.ArgumentList.Arguments[^2].ToString() == "cancellationToken" &&
                     call.ArgumentList.Arguments[^1].ToString() == "entryDeadline.Snapshot"
                   : call.ArgumentList.Arguments[^2].ToString() == "method" &&
                     call.ArgumentList.Arguments[^1].ToString() == "cancellationToken") &&
               stub[firstBody..].Contains("method.ResponseNullable", StringComparison.Ordinal),
            "the original and intercepted output pumps consume the captured facts");
        var proxy = generated.FirstOrDefault(static text => text.Contains("private sealed class __Proxy_"));
        if (proxy is null)
            throw new Exception("Expected generated proxy source.");
        Ensure(proxy.Contains("InvokeUnaryAsync"), "Unary invoker");
        Ensure(proxy.Contains("InvokeOneWayAsync"), "OneWay invoker");
        Ensure(proxy.Contains("InvokeClientStreamingAsync"), "ClientStreaming invoker");
        Ensure(proxy.Contains("InvokeServerStreamingAsync"), "ServerStreaming invoker");
        Ensure(proxy.Contains("InvokeDuplexStreamingAsync"), "DuplexStreaming invoker");
        Ensure(allGenerated.Contains("readonly struct __IHelloService_SharpLinkRequest_"), "Generated request struct");
        Ensure(proxy.Contains("private readonly global::__IHelloService_SharpLinkRequestCodec_"), "Generated request codec");
        Ensure(allGenerated.Contains("Span<byte> tmp_"), "Segmented fixed-width arguments must use stack scratch");
        Ensure(!allGenerated.Contains("byte[] tmp_"), "Segmented fixed-width arguments must not allocate arrays");
        Ensure(!proxy.Contains("Action<IBufferWriter<byte>>"), "Captured payload delegate must not be generated");
        Ensure(!proxy.Contains("InvokeCancellableWithTimeoutAsync"), "Legacy combinatorial API must not be generated");
        Ensure(allGenerated.Contains("SupportsCancellation = true", StringComparison.Ordinal) &&
               !stub.Contains("public bool SupportsCancellation(", StringComparison.Ordinal) &&
               !stub.Contains("InvokeNoReturnCancellableAsync(", StringComparison.Ordinal),
            "streaming stubs must publish framework cancellation support");
        Ensure(allGenerated.Contains(
                "RpcMethodKind.ClientStreaming, true, true, false, null, false, 1, false)",
                StringComparison.Ordinal),
            "single client-stream count must be generated deterministically");
        Ensure(allGenerated.Contains(
                "RpcMethodKind.ClientStreaming, true, true, false, null, false, 2, false)",
                StringComparison.Ordinal),
            "multiple client-stream count must be generated deterministically");
        Ensure(CountOccurrences(stub, "SupportsCancellation = true") == 4 &&
               CountOccurrences(manifest, "SupportsCancellation = true") == 4,
            "client, server, and duplex streaming methods must all support framework cancellation");
        return Task.CompletedTask;
    }

    [Test]
    public Task SmallOneWaySizingShouldNotBindToContractNamespaceTypes()
    {
        const string source = """
using System.Threading.Tasks;
using SharpLink.Sdk;

namespace Consumer;

public interface IRpcSizedCodec<T> { void UserMethod(); }
public interface IRpcSizedCodecSnapshot { }

[RpcContract]
public interface IEvents : IService
{
    [Oneway, NonCancellable]
    ValueTask Notify(int value);
}
""";
        EnsureGeneratorOutputCompiles(source, RealAbstractionsCompilationReference.Create());
        return Task.CompletedTask;
    }

    [Test]
    public Task GeneratedProxyLocalsShouldNotCollideWithUserParameters()
    {
        var source = BuildSource("""
[SharpLink.Sdk.RpcContract]
public interface ILocalNameContract : SharpLink.Sdk.IService
{
    ValueTask<int> Invoke(
        int __request,
        int __request_,
        IAsyncEnumerable<int> __streams,
        IAsyncEnumerable<int> __streams_,
        CancellationToken cancellationToken);
}
""");

        var generated = string.Join("\n", RunGeneratorAndGetSources(source));
        Ensure(!generated.Contains("        var __request =", StringComparison.Ordinal),
            "generated request local must not shadow a user parameter");
        Ensure(!generated.Contains("        var __request_ =", StringComparison.Ordinal),
            "generated request local must skip chained user collisions");
        Ensure(!generated.Contains("        var __streams =", StringComparison.Ordinal),
            "generated streams local must not shadow a user parameter");
        Ensure(!generated.Contains("        var __streams_ =", StringComparison.Ordinal),
            "generated streams local must skip chained user collisions");
        return Task.CompletedTask;
    }

    [Test]
    public Task ResponseNullabilityMustParticipateInGeneratedMethodFingerprint()
    {
        var required = BuildSource("""
#nullable enable
[SharpLink.Sdk.RpcContract]
public interface IResponseFingerprintContract : SharpLink.Sdk.IService
{
    ValueTask<string> Resolve(CancellationToken cancellationToken);
}
""");

        var optional = BuildSource("""
#nullable enable
[SharpLink.Sdk.RpcContract]
public interface IResponseFingerprintContract : SharpLink.Sdk.IService
{
    ValueTask<string?> Resolve(CancellationToken cancellationToken);
}
""");

        var requiredFingerprint = GetFirstGeneratedMethodFingerprint(required);
        var optionalFingerprint = GetFirstGeneratedMethodFingerprint(optional);

        Ensure(!string.Equals(requiredFingerprint, optionalFingerprint, StringComparison.Ordinal),
            "required and nullable responses must not publish the same runtime method fingerprint");
        return Task.CompletedTask;
    }

    [Test]
    public Task RouteMarkerWithoutGeneratedManifestShouldReportSharplink040()
    {
        var source = BuildSource("""
[SharpLink.Sdk.RpcContract]
public interface IOrdersService : SharpLink.Sdk.IService
{
    ValueTask<int> GetAsync(int value, CancellationToken cancellationToken);
}
""");
        source = AddAssemblyAttribute(
            source,
            "[assembly: SharpLink.Sdk.SharpLinkClusterContractAssembly(\"orders\", typeof(string))]");

        EnsureHasRule(source, "SHARPLINK040");
        return Task.CompletedTask;
    }
}
