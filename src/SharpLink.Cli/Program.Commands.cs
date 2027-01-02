using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.DynamicClient;
using SharpLink.Schema;

namespace SharpLink.Cli;

internal static partial class Program
{
    private static async Task RunConnectedAsync(
        ISharpLinkSchemaPeer client, Options options, TextWriter output, TextWriter error, CancellationToken ct, CancellationToken caller)
    {
        if (long.TryParse(options.Contract, NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var id) && id != 0 && !options.Assembly)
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

        var selected = id == 0
            ? SharpLinkDynamicClient.ResolveName(entries, options.Contract!)
            : entries.SingleOrDefault(e => e.ContractId == id)
                ?? throw new SharpLinkException(SharpLinkErrorCode.NotFound, "No visible contract with this ID.");
        if (options.Assembly)
        {
            if (options.Verbose)
                await error.WriteLineAsync($"Contract {selected.ContractId} owner {selected.AssemblyHash}");
            var assembly = new ContractSource.AssemblySource(selected.AssemblyHash);
            foreach (var entry in entries.Where(e => e.AssemblyHash == selected.AssemblyHash).OrderBy(e => e.ContractId))
            {
                try
                {
                    var document = await FetchAsync(client, entry, ct);
                    assembly.Add(Decode(document));
                }
                catch (Exception failure) when (failure is InvalidDataException or SharpLinkException)
                {
                    // A missing or inconsistent document cannot identify itself. Use the requested entry.
                    failure.Data["ContractId"] ??= entry.ContractId;
                    throw;
                }
            }
            await WriteAsync(assembly.Finish(), options, output, ct);
            return;
        }

        await ConsumeAsync(await FetchAsync(client, selected, ct));

        async Task ConsumeAsync(SharpLinkSchemaDocument document)
        {
            if (options.Verbose)
                await error.WriteLineAsync($"Contract {document.Entry.ContractId} owner {document.Entry.AssemblyHash}");
            if (options.Command == "call")
            {
                await InvokeAsync(SharpLinkDynamicClient.Create(client, document), options, output, error, ct, caller);
                return;
            }
            var schema = Decode(document);
            await WriteAsync(options.Command == "pull" ? ContractSource.Generate(schema)
                : Encoding.UTF8.GetString(SharpLinkSchemaCodec.Encode(schema)), options, output, ct);
        }
    }

    private static async Task<SharpLinkSchemaDocument> FetchAsync(
        ISharpLinkSchemaPeer client, SharpLinkSchemaEntry entry, CancellationToken ct)
    {
        var document = await client.GetSchemaAsync(entry.ContractId, ct);
        var current = document.Entry;
        if (current == entry) return document;

        // Prefer the changed identity over a revision that advanced with it.
        var path = current.ContractId != entry.ContractId ? "contractId" :
            current.ContractName != entry.ContractName ? "contractName" :
            current.AssemblyHash != entry.AssemblyHash ? "assemblyHash" :
            current.PublisherEpoch != entry.PublisherEpoch ? "publisherEpoch" :
            current.CatalogRevision != entry.CatalogRevision ? "catalogRevision" : "$";
        throw new InvalidDataException("Contract identity changed between list and get.")
        {
            Data = { ["SchemaPath"] = path }
        };
    }

    private static SharpLinkContractSchema Decode(SharpLinkSchemaDocument document)
    {
        var schema = DecodeSchema(document.Utf8Json.Span);
        var name = schema.Namespace.Length == 0 ? schema.ContractName : schema.Namespace + "." + schema.ContractName;
        if (document.Entry.ContractId != schema.ContractId)
            throw Mismatch("contractId");
        if (document.Entry.ContractName != name)
            throw Mismatch("contractName");
        if (document.Entry.AssemblyHash.IsEmpty || document.Entry.AssemblyHash != schema.AssemblyHash)
            throw Mismatch("assemblyHash");
        return schema;

        static InvalidDataException Mismatch(string path)
            => new("The document does not match its discovery entry.") { Data = { ["SchemaPath"] = path } };
    }

    private static async Task InvokeAsync(
        SharpLinkDynamicClient client, Options options, TextWriter output, TextWriter error, CancellationToken ct, CancellationToken caller)
    {
        if (options.PortableOnly)
            SharpLinkPortableWireProfile.Validate(client.Schema);
        var name = options.Method!;
        var candidates = client.Schema.Methods.Where(m => m.Name == name).ToArray();
        if (candidates.Length != 1)
            throw new UsageException("Unknown method.");
        var method = candidates[0];
        if (options.Verbose) await error.WriteLineAsync($"Method {method.MethodId} shape {method.Kind}");
        var input = method.Streams is { Count: > 0 };
        var streaming = method.Kind is SchemaMethodKind.ServerStream or SchemaMethodKind.Duplex ||
            method.HasStreamResponse;
        var arguments = options.Json is null ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(options.Json);
        if (input != (options.Streams is not null))
            throw new UsageException("Supply --streams only for methods with input streams.");
        var streams = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>>(StringComparer.Ordinal);
        if (options.Streams is not null)
        {
            // A terminal response can release the reader before the node has joined every
            // upload. Let the iterators own their JSON instead of disposing it with this call.
            var root = JsonElement.Parse(options.Streams, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (root.ValueKind != JsonValueKind.Object)
                throw new UsageException("Expected a JSON object containing named stream arrays.");
            var expected = method.Streams!;
            if (root.GetPropertyCount() != expected.Count)
                throw new UsageException("The supplied stream names do not match the method.");
            var diagnostics = options.Verbose ? TextWriter.Synchronized(error) : null;
            foreach (var field in expected)
            {
                if (!root.TryGetProperty(field.Name, out var array))
                    throw new UsageException("The supplied stream names do not match the method.");
                if (array.ValueKind != JsonValueKind.Array)
                    throw new UsageException("Expected a JSON array for every input stream.");
                streams.Add(field.Name, Values(array, field.Slot, diagnostics));
            }
        }
        if (!streaming)
        {
            var bytes = input
                ? await client.InvokeClientStreamingAsync(name, streams, arguments, cancellationToken: ct)
                : await client.InvokeAsync(name, arguments, cancellationToken: ct);
            await output.WriteLineAsync(Encoding.UTF8.GetString(bytes).AsMemory(), ct);
            return;
        }

        long count = 0;
        var exit = 0;
        try
        {
            var responses = input
                ? client.InvokeDuplexStreamingAsync(name, streams, arguments, cancellationToken: ct)
                : client.InvokeServerStreamingAsync(name, arguments, cancellationToken: ct);
            await foreach (var bytes in responses.WithCancellation(ct))
            {
                var item = $$$"""{"type":"item","seq":{{{count.ToString(CultureInfo.InvariantCulture)}}},"data":{{{Encoding.UTF8.GetString(bytes)}}}}""";
                await output.WriteLineAsync(item.AsMemory(), ct);
                count++;
            }
        }
        catch (Exception failure)
        {
            exit = ExitCode(failure, caller);
            // The terminal and the process must report the same outcome, even if
            // an interrupt arrives while the terminal is written or uploads drain.
            throw new StreamFailure(failure, exit);
        }
        finally
        {
            // Write one terminal record even when the producer or the caller cancels.
            var status = exit switch
            {
                0 => "ok",
                6 => "timeout",
                130 => "cancelled",
                _ => "error"
            };
            await output.WriteLineAsync($$$"""{"type":"terminal","count":{{{count.ToString(CultureInfo.InvariantCulture)}}},"status":"{{{status}}}"}""");
        }
    }

    private sealed class StreamFailure(Exception error, int code) : Exception("The stream terminated.", error)
    {
        internal int Code { get; } = code;
    }

    // The sender passes its per-upload token to GetAsyncEnumerator. It already
    // includes call cancellation and is set before the credit wait wakes.
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Values(
        JsonElement array, int slot, TextWriter? diagnostics, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var count = 0;
        var completed = false;
        try
        {
            foreach (var item in array.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var bytes = Encoding.UTF8.GetBytes(item.GetRawText());
                count++;
                yield return bytes;
            }
            completed = true;
        }
        finally
        {
            if (diagnostics is not null)
            {
                var status = completed ? "completed" : ct.IsCancellationRequested ? "cancelled" : "stopped";
                await diagnostics.WriteLineAsync(FormattableString.Invariant(
                    $"Upload slot {slot} exited count={count} status={status}"));
            }
        }
    }
}
