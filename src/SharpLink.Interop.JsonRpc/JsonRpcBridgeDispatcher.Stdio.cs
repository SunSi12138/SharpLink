using System.Globalization;
using System.IO.Pipelines;
using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

public sealed partial class JsonRpcBridgeDispatcher
{
    private const int MaxStdioHeaderBytes = 8192;
    private static readonly byte[] Newline = "\n"u8.ToArray();

    /// <summary>Serves a local, bidirectional UTF-8 JSON session. Both streams remain caller-owned.</summary>
    public async Task RunStdioAsync(Stream input, Stream output, ReadOnlyMemory<byte> credentials = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        var id = Guid.NewGuid().ToString("N");
        var identity = await AuthenticateAsync(new SharpLinkAuthenticationRequest(id, credentials, null, null),
            cancellationToken).ConfigureAwait(false);
        var framed = _options.StdioFraming == JsonRpcStdioFraming.ContentLength;
        var reader = PipeReader.Create(input, new StreamPipeReaderOptions(leaveOpen: true));
        try
        {
            var session = new Session(this, id, identity, _options.TrustStdioForSchemaIntrospection, send: async (message, token) =>
            {
                if (framed)
                {
                    var header = FormattableString.Invariant($"Content-Length: {message.Length}\r\n\r\n");
                    await output.WriteAsync(Encoding.ASCII.GetBytes(header), token).ConfigureAwait(false);
                }
                await output.WriteAsync(message, token).ConfigureAwait(false);
                if (!framed) await output.WriteAsync(Newline, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            });
            await session.RunAsync(framed ? ReadContentAsync : ReadLineAsync, cancellationToken, drainOnEof: true)
                .ConfigureAwait(false);
        }
        finally { await reader.CompleteAsync().ConfigureAwait(false); }

        async ValueTask<byte[]?> ReadLineAsync(CancellationToken token)
        {
            while (true)
            {
                var result = await reader.ReadAsync(token).ConfigureAwait(false);
                var buffer = result.Buffer;
                var delimiter = buffer.PositionOf((byte)'\n');
                var line = delimiter.HasValue ? buffer.Slice(0, delimiter.Value) : buffer;
                if (!line.IsEmpty && line.Slice(line.Length - 1).FirstSpan[0] == '\r')
                    line = line.Slice(0, line.Length - 1);
                if (line.Length > _options.MaxJsonPayloadBytes) throw Limit();
                if (delimiter.HasValue || result.IsCompleted)
                {
                    var data = line.ToArray();
                    reader.AdvanceTo(delimiter is { } position ? buffer.GetPosition(1, position) : buffer.End);
                    if (data.Length != 0) return data;
                    if (!delimiter.HasValue) return null;
                }
                else reader.AdvanceTo(buffer.Start, buffer.End);
            }
        }

        async ValueTask<byte[]?> ReadContentAsync(CancellationToken token)
        {
            int length;
            while (true)
            {
                var result = await reader.ReadAsync(token).ConfigureAwait(false);
                var buffer = result.Buffer;
                if (result.IsCompleted && buffer.IsEmpty)
                {
                    reader.AdvanceTo(buffer.End);
                    return null;
                }
                if (TryReadHeaders(buffer, out var header, out var end))
                {
                    length = ParseContentLength(header);
                    if (length > _options.MaxJsonPayloadBytes) throw Limit();
                    reader.AdvanceTo(end);
                    break;
                }
                if (buffer.Length >= MaxStdioHeaderBytes) throw Limit();
                if (result.IsCompleted) throw FramingError();
                reader.AdvanceTo(buffer.Start, buffer.End);
            }

            var body = await reader.ReadAtLeastAsync(length, token).ConfigureAwait(false);
            if (body.Buffer.Length < length) throw FramingError();
            var payload = body.Buffer.Slice(0, length);
            var data = payload.ToArray();
            reader.AdvanceTo(payload.End);
            return data;
        }
    }

    private static bool TryReadHeaders(ReadOnlySequence<byte> input, out ReadOnlySequence<byte> header,
        out SequencePosition end)
    {
        var reader = new SequenceReader<byte>(input.Slice(0, Math.Min(input.Length, MaxStdioHeaderBytes)));
        var success = reader.TryReadTo(out header, "\r\n\r\n"u8);
        end = reader.Position;
        return success;
    }

    private static int ParseContentLength(ReadOnlySequence<byte> header)
    {
        var bytes = header.ToArray();
        if (!System.Text.Ascii.IsValid(bytes)) throw FramingError();
        int length = 0;
        foreach (var line in Encoding.ASCII.GetString(bytes).Split("\r\n", StringSplitOptions.None))
        {
            var split = line.IndexOf(':');
            if (split <= 0 || line.Any(static c => char.IsControl(c) && c != '\t')) throw FramingError();
            var name = line.AsSpan(0, split);
            if (name.ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-".AsSpan()))
                throw FramingError();
            if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            if (length != 0 || !int.TryParse(line.AsSpan(split + 1).Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out length) || length <= 0)
                throw FramingError();
        }
        return length > 0 ? length : throw FramingError();
    }

    private static SharpLinkException FramingError()
        => new(SharpLinkErrorCode.ProtocolViolation, "Invalid or truncated JSON-RPC Content-Length frame.");
}
