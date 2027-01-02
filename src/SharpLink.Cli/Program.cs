using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Schema;

namespace SharpLink.Cli;

internal static partial class Program
{
    private const string Usage = """
        sharplink list <host:port>
        sharplink get <host:port> <contract> [--output schema.json]
        sharplink pull <host:port> <contract> [--assembly] [--output Contracts.cs]
        sharplink pull --schema schema.json [--output Contract.cs]
        sharplink call <host:port> <contract> <method> [--json JSON] [--streams JSON]

        Use a fully qualified or unique short contract name or a decimal contract ID.
        --verbose reports endpoint, selection and method shape on stderr.
        Network options include --auth-env NAME and --tls HOSTNAME.
        --portable-only requires a PortableOnly handshake for list, get, pull or call.
        --assembly pulls and verifies the full visible contract assembly.
        --timeout SECONDS defaults to 30. --force permits replacing --output.
        """;

    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cancellation.Cancel();
        }
        Console.CancelKeyPress += Cancel;
        try
        {
            return await RunAsync(args, Console.Out, Console.Error, cancellation.Token);
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }

    internal static async Task<int> RunAsync(
        string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (args is ["--help" or "-h" or "help"])
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }
        var connecting = false;
        var readingSchema = false;
        try
        {
            var options = Options.Parse(args);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.Timeout));
            timeout.Token.ThrowIfCancellationRequested();
            if (options.SchemaFile is not null)
            {
                readingSchema = true;
                var schema = await ReadSchemaAsync(options.SchemaFile, timeout.Token);
                var source = ContractSource.Generate(schema);
                readingSchema = false;
                await WriteAsync(source, options, output, timeout.Token);
            }
            else
            {
                await using var node = Connect(options);
                connecting = true;
                if (options.Verbose) await error.WriteLineAsync($"Endpoint {options.Endpoint}");
                await node.StartAsync(timeout.Token);
                await using var session = await node.OpenSessionAsync("target", timeout.Token);
                connecting = false;
                await RunConnectedAsync(session, options, output, error, timeout.Token, cancellationToken);
            }
            return 0;
        }
        catch (UsageException ex)
        {
            await error.WriteLineAsync(ex.Message);
            await error.WriteLineAsync(Usage);
            return 2;
        }
        catch (Exception ex)
        {
            var terminal = ex as StreamFailure;
            var failure = terminal?.InnerException ?? ex;
            var code = terminal?.Code ?? ExitCode(failure, cancellationToken, connecting, readingSchema);
            var message = code switch
            {
                2 => "Invalid input or unsupported schema.",
                3 => "Endpoint unavailable.",
                4 => "Request rejected.",
                5 => "Execution or output failed.",
                6 => "Timed out.",
                _ => "Cancelled."
            };
            if (failure is SharpLinkException rpc && Enum.IsDefined(rpc.Code))
                message += $" ({rpc.Code})";
            if (failure.Data["SchemaPath"] is string path)
                message += $" Check {path}.";
            if (failure.Data["ContractId"] is long contractId)
                message += $" Contract {contractId.ToString(CultureInfo.InvariantCulture)}.";
            if (failure.Data["MaxSourceLength"] is int sourceLimit)
                message += $" Source limit is {sourceLimit} bytes.";
            if (failure.Data["MaxSchemaBytes"] is int limit)
                message += $" Schema limit is {limit} bytes.";
            // Transport, JSON and file exceptions may contain secrets, peer text or local paths.
            await error.WriteLineAsync(message);
            return code;
        }
    }

    private static int ExitCode(Exception error, CancellationToken token, bool connecting = false, bool readingSchema = false)
    {
        if (token.IsCancellationRequested) return 130;
        if (error is OperationCanceledException or TimeoutException ||
            error is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded }) return 6;
        if (error is JsonException or UsageException or InvalidDataException ||
            readingSchema && error is (SharpLinkException or FileNotFoundException or DirectoryNotFoundException
                or UnauthorizedAccessException or PathTooLongException or ArgumentException)) return 2;
        if (error is SharpLinkException rpc)
        {
            return rpc.Code switch
            {
                SharpLinkErrorCode.InvalidArgument or SharpLinkErrorCode.OutOfRange => 2,
                SharpLinkErrorCode.AuthenticationExpired or SharpLinkErrorCode.AuthenticationRejected or
                    SharpLinkErrorCode.AuthorizationDenied or SharpLinkErrorCode.PermissionDenied or
                    SharpLinkErrorCode.NotFound or SharpLinkErrorCode.Unimplemented or
                    SharpLinkErrorCode.FailedPrecondition or SharpLinkErrorCode.ProtocolViolation => 4,
                SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.ConnectionClosed or
                    SharpLinkErrorCode.HeartbeatTimeout => 3,
                _ => 5
            };
        }
        return connecting ? 3 : 5;
    }

    private static SharpLinkNode Connect(Options options)
    {
        var endpoint = options.Endpoint!;
        var builder = SharpLinkNode.CreateBuilder()
            .UseGeneratedManifests([])
            .OutboundOnly("target")
            .UseLimits(new NodeLimits
            {
                HandshakeTimeout = TimeSpan.FromSeconds(options.Timeout),
                CallTimeout = TimeSpan.FromSeconds(options.Timeout)
            })
            .DialTcp("target", endpoint.Host, endpoint.Port, options.TlsHost is { } host
                ? new SslClientAuthenticationOptions { TargetHost = host } : null);
        if (options.PortableOnly) builder.RequirePortableWireProfile("target");
        if (options.AuthEnv is { } variable)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(value))
                throw new UsageException("The specified authentication environment variable is empty or unset.");
            ReadOnlyMemory<byte> bytes = Encoding.UTF8.GetBytes(value);
            builder.UseCredentials("target", SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult(bytes)));
        }
        else builder.AllowAnonymous("target");
        return builder.Build();
    }

    private static async Task<SharpLinkContractSchema> ReadSchemaAsync(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        var maxBytes = new SharpLinkSchemaValidationOptions().MaxSchemaBytes;
        if (file.Length > maxBytes)
        {
            var error = new InvalidDataException("Schema file exceeds the size limit.");
            error.Data["SchemaPath"] = "$";
            error.Data["MaxSchemaBytes"] = maxBytes;
            throw error;
        }
        var bytes = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(bytes, ct);
        return DecodeSchema(bytes);
    }

    private static SharpLinkContractSchema DecodeSchema(ReadOnlySpan<byte> bytes)
    {
        try { return SharpLinkSchemaCodec.Decode(bytes); }
        catch (SharpLinkException error)
        {
            error.Data["SchemaPath"] ??= "$";
            throw;
        }
    }

    private static async Task WriteAsync(string value, Options options, TextWriter output, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (options.Output is null)
        {
            await output.WriteAsync(value.AsMemory(), ct);
            return;
        }

        await WriteFileAsync(options.Output, options.Force,
            (file, token) => file.WriteAsync(Encoding.UTF8.GetBytes(value), token), ct);
    }

    internal static async Task WriteFileAsync(string path, bool overwrite,
        Func<Stream, CancellationToken, ValueTask> write, CancellationToken ct)
    {
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (file)
                await write(file, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private sealed class UsageException(string message) : Exception(message);

    private sealed record Options(
        string Command, DnsEndPoint? Endpoint, string? Contract, string? Method, string? SchemaFile,
        string? Output, bool Force, bool Assembly, bool PortableOnly, string? AuthEnv, string? TlsHost,
        string? Json, string? Streams, int Timeout, bool Verbose)
    {
        public static Options Parse(string[] args)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var positional = new List<string>();
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                {
                    positional.Add(arg);
                    continue;
                }
                var flag = arg is "--force" or "--assembly" or "--portable-only" or "--verbose";
                if ((!flag && (arg is not ("--schema" or "--auth-env" or "--tls" or "--output" or
                        "--json" or "--streams" or "--timeout") || ++i >= args.Length ||
                        string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))) ||
                    !values.TryAdd(arg, flag ? "" : args[i]))
                    throw new UsageException("Invalid, missing or duplicate command option.");
            }

            var offline = values.GetValueOrDefault("--schema");
            var portableOnly = values.ContainsKey("--portable-only");
            var command = positional.FirstOrDefault();
            var expected = command switch
            {
                "list" => 2,
                "get" => 3,
                "pull" => offline is null ? 3 : 1,
                "call" => 4,
                _ => -1
            };
            var timeout = 30;
            DnsEndPoint? endpoint = null;
            if (positional.Count != expected || positional.Any(string.IsNullOrWhiteSpace) ||
                (offline is not null && (command != "pull" || portableOnly ||
                    values.ContainsKey("--auth-env") || values.ContainsKey("--tls"))) ||
                (values.ContainsKey("--assembly") && (command != "pull" || offline is not null)) ||
                (values.ContainsKey("--force") && !values.ContainsKey("--output")) ||
                (values.ContainsKey("--output") && command is not ("pull" or "get")) ||
                (command != "call" && (values.ContainsKey("--json") || values.ContainsKey("--streams"))) ||
                (offline is null && (endpoint = ParseEndpoint(positional[1])) is null) ||
                (values.TryGetValue("--timeout", out var seconds) &&
                    (!int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out timeout) ||
                    timeout is < 1 or > 86400)))
                throw new UsageException("Invalid arguments.");

            return new Options(command!, endpoint, positional.ElementAtOrDefault(2), positional.ElementAtOrDefault(3),
                offline, values.GetValueOrDefault("--output"), values.ContainsKey("--force"),
                values.ContainsKey("--assembly"), portableOnly, values.GetValueOrDefault("--auth-env"),
                values.GetValueOrDefault("--tls"), values.GetValueOrDefault("--json"),
                values.GetValueOrDefault("--streams"), timeout, values.ContainsKey("--verbose"));
        }

        private static DnsEndPoint? ParseEndpoint(string address)
        {
            if (IPEndPoint.TryParse(address, out var ip) && ip.Port != 0)
                return new DnsEndPoint(ip.Address.ToString(), ip.Port);
            var split = address.LastIndexOf(':');
            if (split < 1 || !ushort.TryParse(address.AsSpan(split + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var port) || port == 0) return null;
            var name = address[..split];
            return Uri.CheckHostName(name) == UriHostNameType.Dns ? new DnsEndPoint(name, port) : null;
        }
    }
}
