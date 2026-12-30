using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using SharpLink.Client;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Protocol;

public sealed class JsonRpcManifestRegistrationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel] // A custom manifest is visible to all default-source consumers while registered.
    public async Task ServiceAndProxyRejectInconsistentPublishedMethodsAtomically(bool forward)
    {
        var manifest = new Manifest();
        SharpLinkGeneratedAssemblyCatalog.Register(manifest);
        try
        {
            await using var client = SharpLinkClientBuilder.Create()
                .UseGeneratedManifestSource(new FixedGeneratedManifestSource([manifest]))
                .UseTcp("127.0.0.1", 1).UseRequestTimeout().Build();
            var proxy = client.CreateProxy<IValues>();
            await using var gateway = new JsonRpcBridgeDispatcher(new() { EnableSchemaIntrospection = true });
            void Register()
            {
                if (forward) gateway.RegisterProxy(proxy);
                else gateway.RegisterService<IValues>(new Values());
            }

            var read = new SchemaMethodDescriptor("Read", 1, 31, -1, 0);
            var next = new SchemaMethodDescriptor("Next", 2, 32, -1, 0);
            // ABI 6 originally omitted containing types from a nested contract's schema namespace.
            var schema = new SharpLinkContractSchema("IValues", "1", ContractId,
                [new("Int32", SchemaTypeKind.Int32)], [read, next], typeof(IValues).Namespace!);
            void Reject(SharpLinkContractSchema invalid)
            {
                manifest.Document = SharpLinkSchemaCodec.Encode(invalid);
                try { Register(); }
                catch (InvalidOperationException) { return; }
                throw new Exception($"Unexpected registration of {invalid.ContractName}.{invalid.Methods[1]}.");
            }

            // All variants pass standalone schema validation and keep the original method IDs.
            Reject(schema with { Methods = [read, next with { Name = "Reset" }] });
            Reject(schema with { Methods = [read, next with { SignatureHash = 99 }] });
            Reject(schema with { Methods = [read, next with { HasCancellationToken = true }] });
            Reject(schema with { Methods = [read, next with { Kind = SchemaMethodKind.ServerStream }] });
            Reject(schema with { Methods = [read, next with { ResponseTypeIndex = -1 }] });
            Reject(schema with { Methods = [read, next with { IsOneWay = true, ResponseTypeIndex = -1 }] });
            Reject(schema with { ContractName = "Other" });
            Reject(schema with { Namespace = "Other" });

            var listing = await gateway.HandleMessageAsync(
                """{"jsonrpc":"2.0","id":1,"method":"sharplink.schema.list"}"""u8.ToArray());
            using var before = JsonDocument.Parse(listing!);
            if (before.RootElement.GetProperty("result").GetArrayLength() != 0)
                throw new Exception("Failed registration published a schema.");

            // Retrying on the same dispatcher also catches a leaked first route. Hidden is not published.
            manifest.Document = SharpLinkSchemaCodec.Encode(schema);
            Register();
            if (!forward)
            {
                var reply = await gateway.HandleMessageAsync(
                    """{"jsonrpc":"2.0","id":2,"method":"IValues.Next"}"""u8.ToArray());
                using var response = JsonDocument.Parse(reply!);
                if (response.RootElement.GetProperty("result").GetInt32() != 42)
                    throw new Exception("The corrected method did not reach its declared execution body.");
            }
        }
        finally
        {
            RollbackTestIsolation.RemoveManifestFromCatalog(manifest);
        }
    }

    private const long ContractId = 86_001;
    private interface IValues : IService
    {
        int Read();
        int Next();
        int Hidden();
    }

    private sealed class Values : IValues
    {
        public int Read() => 41;
        public int Next() => 42;
        public int Hidden() => 43;
    }

    private sealed class Manifest : ISharpLinkGeneratedSchemaManifest, IRpcStub
    {
        internal byte[] Document { get; set; } = [];
        public ReadOnlySpan<byte> GetSchema(Type type) => type == typeof(IValues) ? Document : default;
        public int ApiVersion => SharpLinkGeneratedManifestVersions.Api;
        public int ProtocolVersion => SharpLinkGeneratedManifestVersions.Protocol;
        public string GeneratorVersion => "test";
        public Assembly OwnerAssembly => typeof(IValues).Assembly;
        public RpcHash128 RpcAssemblyHash => new(86_001, 86_002);
        public string CompileTimeDescriptor => "json-rpc-registration";
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => [];
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => [];
        public IReadOnlyList<string> Dependencies => [];
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts { get; }

        public Manifest()
        {
            Contracts = [new(typeof(IValues), typeof(IValues).FullName!.Replace('+', '.'), ContractId,
                new string('a', 64), [Method("Read", 1), Method("Next", 2), Method("Hidden", 3)],
                static (_, _) => new Values(), _ => this)];
        }

        private static SharpLinkGeneratedMethodDescriptor Method(string name, long id)
            => new(name, "", "Int32", new string('b', 64),
                new(ContractId, id, RpcMethodKind.Unary, true, false, false, null))
            { SignatureHash = (ulong)id + 30 };

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            method = new(Contracts[0].Methods[(int)methodId - 1].Invocation, Execute);
            return true;
        }

        private static ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output, CancellationToken token,
            in RpcGeneratedEntryDeadline deadline)
        {
            var values = (IValues)service;
            var value = method.MethodId switch { 1 => values.Read(), 2 => values.Next(), _ => values.Hidden() };
            BinaryPrimitives.WriteInt32LittleEndian(output!.GetSpan(4), value);
            output.Advance(4);
            return ValueTask.CompletedTask;
        }
    }
}
