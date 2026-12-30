using System.Linq;
using SharpLink.Client;
using SharpLink.Schema;
using SharpLink.Server;

namespace SharpLink.UnitTests.Protocol;

public sealed class SchemaAssemblyBoundaryTests
{
    [Test]
    public void InterpretedSchemaTypesBelongToTheOptionalPackage()
    {
        var schema = typeof(SharpLinkSchemaCodec).Assembly;
        var abstractions = typeof(SharpLinkException).Assembly;
        if (schema.GetName().Name != "SharpLink.Schema" || abstractions.GetName().Name != "SharpLink.Abstractions")
            throw new InvalidOperationException("Unexpected schema or contract assembly identity.");

        Type[] models =
        [
            typeof(SchemaTypeKind), typeof(SchemaMethodKind), typeof(SchemaFieldDescriptor),
            typeof(SchemaTypeDescriptor), typeof(SchemaMethodDescriptor), typeof(SharpLinkContractSchema),
            typeof(SchemaEnumDescriptor), typeof(SchemaEnumMember), typeof(SharpLinkSchemaValidationOptions)
        ];
        foreach (var type in models)
        {
            if (type.Assembly != schema || type.Namespace != "SharpLink.Schema" ||
                abstractions.GetType("SharpLink.Abstractions." + type.Name) is not null)
                throw new InvalidOperationException($"Unexpected schema model ownership for {type}.");
        }
    }

    [Test]
    public void NativeDiscoveryRequiresNoSchemaInterpreter()
    {
        var abstractions = typeof(SharpLinkException).Assembly;
        Type[] native =
        [
            typeof(SharpLinkDiscoverableAttribute), typeof(SharpLinkGeneratedSchemas),
            typeof(PortableTimestamp), typeof(PortableUuid), typeof(SharpLinkSchemaEntry), typeof(SharpLinkSchemaDocument)
        ];
        foreach (var type in native)
            if (type.Assembly != abstractions)
                throw new InvalidOperationException($"Native schema type {type} must remain in Abstractions.");

        foreach (var assembly in new[]
                 {
                     abstractions, typeof(RpcSession).Assembly, typeof(SharpLinkClientBuilder).Assembly,
                     typeof(SharpLinkServerBuilder).Assembly
                 })
            if (assembly.GetReferencedAssemblies().Any(reference => reference.Name == "SharpLink.Schema"))
                throw new InvalidOperationException($"{assembly.GetName().Name} directly references the schema interpreter.");
    }
}
