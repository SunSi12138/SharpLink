using System.Reflection;
using System.Reflection.Metadata;

namespace SharpLink.Runtime;

/// <summary>Identifies pre-v7 locators without resolving their removed CLR types.</summary>
internal static class SharpLinkLegacyManifest
{
    // Reading CustomAttributeData for API 3-6 can fail before we even see the old
    // locator. The attribute and the interfaces implemented by its Type argument
    // lived in the old namespace. Decode only their version stamps for diagnostics.
    internal static unsafe string? GetRejection(Assembly assembly)
    {
        if (assembly.IsDynamic || !assembly.TryGetRawMetadata(out var metadata, out var length))
            return null;

        try
        {
            var reader = new MetadataReader(metadata, length, MetadataReaderOptions.None);
            foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attribute = reader.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference)
                    continue;
                var constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (constructor.Parent.Kind != HandleKind.TypeReference)
                    continue;
                var type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
                var currentNamespace = reader.StringComparer.Equals(type.Namespace, "SharpLink.Abstractions.Generated");
                if ((!currentNamespace && !reader.StringComparer.Equals(type.Namespace, "SharpLink.Abstractions")) ||
                    !reader.StringComparer.Equals(type.Name, nameof(SharpLinkGeneratedAssemblyManifestAttribute)))
                    continue;

                var blob = reader.GetBlobReader(attribute.Value);
                if (blob.ReadUInt16() != 1 || blob.ReadSerializedString() is null)
                    throw new BadImageFormatException("Invalid legacy SharpLink manifest locator.");

                // The original API 3 constructor carried only a System.Type. The trailing
                // ushort is the custom attribute named-argument count.
                if (blob.RemainingBytes == sizeof(ushort))
                    return SharpLinkGeneratedManifestCompatibility.FormatVersionMismatch(
                        3, 2, "<unavailable: legacy API 3 locator>");

                var api = blob.ReadInt32();
                var protocol = blob.ReadInt32();
                var generator = blob.ReadSerializedString();
                var identity = blob.RemainingBytes == sizeof(ushort)
                    ? "<missing: pre-current ABI locator>"
                    : blob.ReadSerializedString();
                // A current locator also carries an explicit schema format. Leave
                // validation of all six fields to the typed metadata path.
                if (currentNamespace && blob.RemainingBytes >= sizeof(int) + sizeof(ushort))
                    continue;
                return SharpLinkGeneratedManifestCompatibility.FormatVersionMismatch(api, protocol, generator, identity);
            }
            return null;
        }
        finally
        {
            // The metadata pointer is borrowed from a potentially collectible assembly.
            GC.KeepAlive(assembly);
        }
    }
}
