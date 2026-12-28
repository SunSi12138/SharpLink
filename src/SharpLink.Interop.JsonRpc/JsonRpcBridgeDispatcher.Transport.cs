using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static SharpLink.Interop.JsonRpc.JsonRpcWire;

namespace SharpLink.Interop.JsonRpc;

/// <summary>ASP.NET Core endpoint registration for a JSON-RPC dispatcher.</summary>
public static class JsonRpcEndpointExtensions
{
    /// <summary>Maps POST at the specified path and a WebSocket endpoint under /ws. Enable WebSockets on the host.</summary>
    public static IEndpointRouteBuilder MapSharpLinkJsonRpc(this IEndpointRouteBuilder endpoints,
        JsonRpcBridgeDispatcher dispatcher, string path = "/rpc")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        endpoints.MapPost(path, (RequestDelegate)dispatcher.HandleHttpAsync);
        endpoints.Map(path.TrimEnd('/') + "/ws", (RequestDelegate)dispatcher.HandleWebSocketAsync);
        return endpoints;
    }
}

public sealed partial class JsonRpcBridgeDispatcher
{
    private const string HeaderPrefix = "X-SharpLink-Meta-";
    private const string TimeoutHeader = "X-SharpLink-Timeout-Ms";

    /// <summary>Processes a JSON-RPC HTTP POST, returning 204 for a notification-only payload.</summary>
    public Task HandleHttpAsync(HttpContext context) => HandleNetworkAsync(context, false);

    /// <summary>Validates the transport, Origin and credentials before accepting a WebSocket upgrade.</summary>
    public Task HandleWebSocketAsync(HttpContext context) => HandleNetworkAsync(context, true);

    private async Task HandleNetworkAsync(HttpContext context, bool bidirectional)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        var connection = context.Connection;
        var token = context.RequestAborted;
        if (!bidirectional && !HttpMethods.IsPost(request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        try
        {
            var local = EndPoint(connection.LocalIpAddress, connection.LocalPort);
            var remote = EndPoint(connection.RemoteIpAddress, connection.RemotePort);
            if (!IsLoopback(local) || !IsLoopback(remote))
            {
                if (!request.IsHttps || _options.Authenticator is null)
                    throw new SharpLinkException(SharpLinkErrorCode.AuthenticationRejected, "TLS and authentication required.");
            }
            if (bidirectional)
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                if (request.Headers.TryGetValue("Origin", out var origins) &&
                    (origins.Count != 1 || string.IsNullOrWhiteSpace(origins[0])
                    || !_options.AllowedOrigins.Contains(origins[0]!, StringComparer.OrdinalIgnoreCase)))
                    throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "WebSocket origin rejected.");
            }
            var credential = _options.ExtractCredentials?.Invoke(context) ?? default;
            var identity = await AuthenticateAsync(new SharpLinkAuthenticationRequest(
                connection.Id, credential, local, remote), token).ConfigureAwait(false);

            var timeout = _options.RequestTimeout;
            var metadata = ReadHeaders(request, ref timeout, _options.MaxMetadataBytes);
            if (!bidirectional)
            {
                if (request.ContentLength is { } size && size > _options.MaxJsonPayloadBytes) throw Limit();
                var input = await ReadBodyAsync(request.Body, token).ConfigureAwait(false);
                var session = new Session(this, connection.Id, identity, metadata: metadata, timeout: timeout);
                var response = await session.DispatchAsync(input, token).ConfigureAwait(false);
                await RespondAsync(context, response, StatusCodes.Status200OK).ConfigureAwait(false);
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            var peer = new Session(this, connection.Id, identity,
                send: (data, ct) => socket.SendAsync(data, WebSocketMessageType.Text, true, ct),
                metadata: metadata, timeout: timeout);
            try
            {
                await peer.RunAsync(ct => ReadFrameAsync(socket, ct), token).ConfigureAwait(false);
                if (socket.State == WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token).ConfigureAwait(false);
            }
            catch (SharpLinkException failure) when (socket.State == WebSocketState.Open)
            {
                var status = failure.Code == SharpLinkErrorCode.ResourceExhausted
                    ? WebSocketCloseStatus.MessageTooBig : WebSocketCloseStatus.InvalidMessageType;
                await socket.CloseOutputAsync(status, null, token).ConfigureAwait(false);
            }
            catch (WebSocketException) { socket.Abort(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (!context.Response.HasStarted)
        {
            var failure = Failure(e, _options.EnableDetailedErrors);
            var status = failure.Code switch
            {
                SharpLinkErrorCode.AuthenticationRejected or SharpLinkErrorCode.AuthenticationExpired => StatusCodes.Status401Unauthorized,
                SharpLinkErrorCode.AuthorizationDenied or SharpLinkErrorCode.PermissionDenied => StatusCodes.Status403Forbidden,
                SharpLinkErrorCode.ResourceExhausted => StatusCodes.Status413PayloadTooLarge,
                SharpLinkErrorCode.InvalidArgument => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status500InternalServerError
            };
            await RespondAsync(context, Error(default, failure), status).ConfigureAwait(false);
        }

        static IPEndPoint? EndPoint(IPAddress? address, int port)
            => address is null ? null : new IPEndPoint(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, port);

        static bool IsLoopback(IPEndPoint? endpoint) => endpoint is not null && IPAddress.IsLoopback(endpoint.Address);
    }

    private static async Task RespondAsync(HttpContext context, byte[]? result, int status)
    {
        if (result is null)
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = result.Length;
        await context.Response.Body.WriteAsync(result, context.RequestAborted).ConfigureAwait(false);
    }

    private async ValueTask<SharpLinkAuthenticationContext?> AuthenticateAsync(
        SharpLinkAuthenticationRequest request, CancellationToken token)
    {
        if (request.Payload.Length > _options.MaxCredentialBytes) throw Limit();
        if (_options.Authenticator is not { } verifier) return null;
        var result = await verifier.AuthenticateAsync(request, token).ConfigureAwait(false);
        if (!result.IsAuthenticated)
            throw new SharpLinkException(result.ErrorCode == SharpLinkErrorCode.Unknown
                ? SharpLinkErrorCode.AuthenticationRejected : result.ErrorCode, "Authentication rejected.");
        if (result.Context?.IsExpired() == true)
            throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication expired.");
        return result.Context;
    }

    private async ValueTask<ReadOnlyMemory<byte>> ReadBodyAsync(Stream body, CancellationToken token)
    {
        using var output = new BoundedWriter(_options.MaxJsonPayloadBytes);
        int count;
        while ((count = await body.ReadAsync(output.GetMemory(4096), token).ConfigureAwait(false)) != 0)
            output.Advance(count);
        return output.WrittenMemory;
    }

    private async ValueTask<byte[]?> ReadFrameAsync(WebSocket socket, CancellationToken token)
    {
        using var message = new BoundedWriter(_options.MaxJsonPayloadBytes);
        while (true)
        {
            var frame = await socket.ReceiveAsync(message.GetMemory(4096), token).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            if (frame.MessageType != WebSocketMessageType.Text)
                throw new SharpLinkException(SharpLinkErrorCode.ProtocolViolation, "Text frames required.");
            message.Advance(frame.Count);
            if (frame.EndOfMessage) return message.WrittenSpan.ToArray();
        }
    }

    /// <summary>Serves a local, bidirectional newline-delimited UTF-8 JSON session. Both streams remain caller-owned.</summary>
    public async Task RunStdioAsync(Stream input, Stream output, ReadOnlyMemory<byte> credentials = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        var id = Guid.NewGuid().ToString("N");
        var identity = await AuthenticateAsync(new SharpLinkAuthenticationRequest(id, credentials, null, null),
            cancellationToken).ConfigureAwait(false);
        var reader = PipeReader.Create(input, new StreamPipeReaderOptions(leaveOpen: true));
        try
        {
            var session = new Session(this, id, identity, trusted: true, send: async (message, token) =>
            {
                await output.WriteAsync(message, token).ConfigureAwait(false);
                await output.WriteAsync("\n"u8.ToArray(), token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            });
            await session.RunAsync(ReadLineAsync, cancellationToken, drainOnEof: true).ConfigureAwait(false);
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
    }

    private static SharpLinkMetadata? ReadHeaders(HttpRequest request, ref TimeSpan timeout, int limit)
    {
        List<KeyValuePair<string, string>> entries = [];
        foreach (var header in request.Headers)
        {
            if (header.Key.Equals(TimeoutHeader, StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(header.Value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                    || ms <= 0) throw Invalid();
                timeout = TimeSpan.FromMilliseconds(Math.Min(ms, timeout.TotalMilliseconds));
            }
            else if (header.Key.StartsWith(HeaderPrefix, StringComparison.OrdinalIgnoreCase))
                entries.Add(new(header.Key[HeaderPrefix.Length..].ToLowerInvariant(), header.Value.ToString()));
        }
        return Metadata(entries, limit);
    }

    private static SharpLinkMetadata? ReadMetadata(JsonElement meta, SharpLinkMetadata? inherited,
        ref TimeSpan timeout, int limit)
    {
        if (meta.ValueKind != JsonValueKind.Object || !Unique(meta)) throw Invalid();
        List<KeyValuePair<string, string>> entries = inherited?.ToList() ?? [];
        foreach (var property in meta.EnumerateObject())
        {
            if (property.NameEquals("timeoutMs"))
            {
                if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var ms) ||
                    ms <= 0) throw Invalid();
                timeout = TimeSpan.FromMilliseconds(Math.Min(ms, timeout.TotalMilliseconds));
            }
            else if (property.Name.StartsWith(HeaderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (property.Value.ValueKind != JsonValueKind.String) throw Invalid();
                entries.Add(new(property.Name[HeaderPrefix.Length..].ToLowerInvariant(), property.Value.GetString()!));
            }
        }
        return Metadata(entries, limit);
    }

    private static SharpLinkMetadata? Metadata(List<KeyValuePair<string, string>> entries, int limit)
    {
        if (entries.Count == 0) return null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        long bytes = sizeof(int);
        foreach (var (key, value) in entries)
        {
            if (string.IsNullOrWhiteSpace(key) || !keys.Add(key)) throw Invalid();
            bytes += 2 * sizeof(int) + Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value);
            if (bytes > limit) throw Limit();
        }
        return new SharpLinkMetadata(entries.ToArray());
    }
}
