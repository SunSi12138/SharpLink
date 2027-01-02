using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SharpLink.Sdk;

namespace SharpLink.DynamicClient;

public sealed partial class SharpLinkDynamicClient
{
    /// <summary>Invokes a unary or one-way method with a JSON object or positional array. Null omits arguments.</summary>
    public async ValueTask<JsonNode?> InvokeNodeAsync(string methodName, JsonNode? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await InvokeAsync(methodName, Arguments(arguments), metadata, cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(result);
    }

    /// <summary>Invokes a unary or one-way method with exact, case-sensitive parameter names, in any order.</summary>
    /// <remarks>Values may belong to another JSON tree. Their parent and property order are preserved.</remarks>
    public async ValueTask<JsonNode?> InvokeNamedAsync(string methodName, IReadOnlyDictionary<string, JsonNode?> arguments,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(arguments);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, value) in arguments)
            {
                writer.WritePropertyName(name);
                WriteNode(writer, value);
            }
            writer.WriteEndObject();
        }
        var result = await InvokeAsync(methodName, buffer.WrittenMemory, metadata, cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(result);
    }

    /// <summary>Starts a server stream. Each output item is a separately owned JSON tree.</summary>
    public IAsyncEnumerable<JsonNode?> InvokeNodeServerStreamingAsync(string methodName, JsonNode? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new SingleReader<JsonNode?>(ReadNodes(InvokeServerStreamingAsync(methodName, Arguments(arguments), metadata, cancellationToken)));
    }

    /// <summary>Uploads named JSON streams and returns the unary result or null for a notification.</summary>
    public async ValueTask<JsonNode?> InvokeNodeClientStreamingAsync(string methodName,
        IReadOnlyDictionary<string, IAsyncEnumerable<JsonNode?>> streams, JsonNode? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await InvokeClientStreamingAsync(methodName, NodeStreams(streams), Arguments(arguments),
            metadata, cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(result);
    }

    /// <summary>Invokes a duplex method using JSON trees. Input streams are enumerated on demand.</summary>
    public IAsyncEnumerable<JsonNode?> InvokeNodeDuplexStreamingAsync(string methodName,
        IReadOnlyDictionary<string, IAsyncEnumerable<JsonNode?>> streams, JsonNode? arguments = null,
        SharpLinkMetadata? metadata = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new SingleReader<JsonNode?>(ReadNodes(InvokeDuplexStreamingAsync(methodName, NodeStreams(streams), Arguments(arguments),
            metadata, cancellationToken)));
    }

    private static Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> NodeStreams(
        IReadOnlyDictionary<string, IAsyncEnumerable<JsonNode?>> streams)
    {
        ArgumentNullException.ThrowIfNull(streams);
        var inputs = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>>(StringComparer.Ordinal);
        foreach (var (name, source) in streams)
        {
            if (name is null || source is null || !inputs.TryAdd(name, WriteNodes(source)))
                throw Invalid($"Missing or duplicate input stream '{name}'.");
        }
        return inputs;
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> WriteNodes(IAsyncEnumerable<JsonNode?> source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return EncodeNode(item);
    }

    private static async IAsyncEnumerable<JsonNode?> ReadNodes(IAsyncEnumerable<byte[]> source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var bytes in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return JsonNode.Parse(bytes);
    }

    // Null as an argument vector means no parameters. Null as an item is a real wire value.
    private static ReadOnlyMemory<byte> Arguments(JsonNode? arguments)
        => arguments is null ? default : EncodeNode(arguments);

    private static ReadOnlyMemory<byte> EncodeNode(JsonNode? value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteNode(writer, value);
        return buffer.WrittenMemory;
    }

    private static void WriteNode(Utf8JsonWriter writer, JsonNode? value)
    {
        if (value is null) writer.WriteNullValue();
        else value.WriteTo(writer);
    }
}
