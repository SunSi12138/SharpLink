using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Client;
using SharpLink.DynamicClient;
using SharpLink.Schema;

namespace SchemaModes;

internal static class Discovery
{
    internal static async Task<SharpLinkDynamicClient> OpenAsync(ISharpLinkClient client, string fingerprint)
    {
        if (SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().Any(x => x.Contracts.Count != 0))
            throw new InvalidDataException("Dynamic clients must run without any generated contracts.");
        await client.ConnectAsync();
        var entry = (await client.ListSchemasAsync()).Single(e => e.ContractName == "SchemaModes.IStore");
        var document = await client.GetSchemaAsync(entry.ContractId);
        if (entry.AssemblyHash.ToString() != fingerprint || entry != document.Entry)
            throw new InvalidDataException("Unexpected schema owner.");
        var view = SharpLinkDynamicClient.Create(client, document);
        if (!SharpLinkSchemaCodec.Encode(view.Schema).SequenceEqual(File.ReadAllBytes("schema.json")))
            throw new InvalidDataException("The dynamic and CLI clients received different schemas.");
        return view;
    }
}
