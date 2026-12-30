using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.DynamicClient;
using SharpLink.Schema;

namespace SharpLink.Cli;

internal static partial class Program
{
    private static async Task RunConnectedAsync(
        ISharpLinkClient client, Options options, TextWriter output, CancellationToken ct)
    {
        if (!options.Assembly && long.TryParse(options.Contract, NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var id) && id != 0)
        {
            var direct = await client.GetSchemaAsync(id, ct);
            if (direct.Entry.ContractId != id)
                throw new InvalidDataException("Unexpected document identity.");
            await ConsumeAsync(direct);
            return;
        }

        var entries = await client.ListSchemasAsync(ct);
        if (options.Command == "list")
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                foreach (var entry in entries)
                {
                    writer.WriteStartObject();
                    writer.WriteString("contractName", entry.ContractName);
                    writer.WriteString("contractId", entry.ContractId.ToString(CultureInfo.InvariantCulture));
                    writer.WriteString("assemblyHash", entry.AssemblyHash.ToString());
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            await output.WriteLineAsync(Encoding.UTF8.GetString(buffer.WrittenSpan).AsMemory(), ct);
            return;
        }

        var matches = entries.Where(e => e.ContractName == options.Contract ||
            e.ContractId.ToString(CultureInfo.InvariantCulture) == options.Contract).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("Expected exactly one visible contract matching the name or ID.");
        var selected = matches[0];
        if (options.Assembly)
        {
            var assembly = new ContractSource.AssemblySource(selected.AssemblyHash);
            foreach (var entry in entries.Where(e => e.AssemblyHash == selected.AssemblyHash).OrderBy(e => e.ContractId))
            {
                var document = await FetchAsync(client, entry, ct);
                assembly.Add(Decode(document));
            }
            await WriteAsync(assembly.Finish(), options, output, ct);
            return;
        }

        await ConsumeAsync(await FetchAsync(client, selected, ct));

        async Task ConsumeAsync(SharpLinkSchemaDocument document)
        {
            if (options.Command == "call")
            {
                await InvokeAsync(SharpLinkDynamicClient.Create(client, document), options, output, ct);
                return;
            }
            var schema = Decode(document);
            await WriteAsync(options.Command == "pull" ? ContractSource.Generate(schema)
                : Encoding.UTF8.GetString(SharpLinkSchemaCodec.Encode(schema)), options, output, ct);
        }
    }

    private static async Task<SharpLinkSchemaDocument> FetchAsync(
        ISharpLinkClient client, SharpLinkSchemaEntry entry, CancellationToken ct)
    {
        var document = await client.GetSchemaAsync(entry.ContractId, ct);
        if (document.Entry != entry)
            throw new InvalidDataException("Contract identity changed between list and get.");
        return document;
    }

    private static SharpLinkContractSchema Decode(SharpLinkSchemaDocument document)
    {
        var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span);
        var name = schema.Namespace.Length == 0 ? schema.ContractName : schema.Namespace + "." + schema.ContractName;
        if (document.Entry.ContractId != schema.ContractId || document.Entry.ContractName != name ||
            document.Entry.AssemblyHash.IsEmpty)
            throw new InvalidDataException("The document does not match its discovery entry.");
        return schema;
    }

    private static async Task InvokeAsync(
        SharpLinkDynamicClient client, Options options, TextWriter output, CancellationToken ct)
    {
        if (options.PortableOnly)
            SharpLinkPortableWireProfile.Validate(client.Schema);
        var name = options.Method!;
        var candidates = client.Schema.Methods.Where(m => m.Name == name).ToArray();
        if (candidates.Length != 1)
            throw new UsageException("Unknown method.");
        var method = candidates[0];
        var input = method.Streams is { Count: > 0 };
        var streaming = method.Kind is SchemaMethodKind.ServerStream or SchemaMethodKind.Duplex ||
            method.HasStreamResponse;
        var arguments = options.Json is null ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(options.Json);
        if (input != (options.Streams is not null))
            throw new UsageException("Supply --streams only for methods with input streams.");
        using var document = options.Streams is null ? null :
            JsonDocument.Parse(options.Streams, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var streams = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>>(StringComparer.Ordinal);
        if (document is not null)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new UsageException("Expected a JSON object containing named stream arrays.");
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Array)
                    throw new UsageException("Expected a JSON array for every input stream.");
                streams.Add(property.Name, Values(property.Value, ct));
            }
            var expected = method.Streams!;
            if (expected.Count != streams.Count || expected.Any(f => !streams.ContainsKey(f.Name)))
                throw new UsageException("The supplied stream names do not match the method.");
        }
        if (!streaming)
        {
            var bytes = input
                ? await client.InvokeClientStreamingAsync(name, streams, arguments, cancellationToken: ct)
                : await client.InvokeAsync(name, arguments, cancellationToken: ct);
            await output.WriteLineAsync(Encoding.UTF8.GetString(bytes).AsMemory(), ct);
            return;
        }

        var responses = input
            ? client.InvokeDuplexStreamingAsync(name, streams, arguments, cancellationToken: ct)
            : client.InvokeServerStreamingAsync(name, arguments, cancellationToken: ct);
        await foreach (var bytes in responses.WithCancellation(ct))
            await output.WriteLineAsync(Encoding.UTF8.GetString(bytes).AsMemory(), ct);
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Values(
        JsonElement array, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        foreach (var item in array.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            yield return Encoding.UTF8.GetBytes(item.GetRawText());
        }
    }
}
