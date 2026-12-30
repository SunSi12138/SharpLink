using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Text;
using System.Text.Encodings.Web;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.DynamicClient;
using SharpLink.Schema;

namespace SharpLink.Cli;

internal static partial class Program
{
    private const string Usage = """
        sharplink list <ip:port>
        sharplink get <ip:port> <contract> [--output schema.json]
        sharplink pull <ip:port> <contract> [--assembly] [--output Contracts.cs]
        sharplink pull --schema schema.json [--output Contract.cs]
        sharplink call <ip:port> <contract> <method> [--json JSON] [--streams JSON]

        Use a fully qualified contract name or decimal contract ID.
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
        try
        {
            var options = Options.Parse(args);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.Timeout));
            timeout.Token.ThrowIfCancellationRequested();
            if (options.SchemaFile is not null)
            {
                var schema = await ReadSchemaAsync(options.SchemaFile, timeout.Token);
                await WriteAsync(ContractSource.Generate(schema), options, output, timeout.Token);
            }
            else
            {
                await using var client = Connect(options);
                await client.ConnectAsync(timeout.Token);
                await RunConnectedAsync(client, options, output, timeout.Token);
            }
            return 0;
        }
        catch (UsageException ex)
        {
            await error.WriteLineAsync(ex.Message);
            await error.WriteLineAsync(Usage);
            return 2;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync(cancellationToken.IsCancellationRequested ? "Cancelled." : "Timed out.");
            return cancellationToken.IsCancellationRequested ? 130 : 1;
        }
        catch (SharpLinkException ex)
        {
            await error.WriteLineAsync($"SharpLink request failed ({ex.Code}).");
            return 1;
        }
        catch (Exception ex)
        {
            await error.WriteLineAsync(JavaScriptEncoder.Default.Encode(ex.Message));
            return 1;
        }
    }

    private static ISharpLinkClient Connect(Options options)
    {
        var builder = SharpLinkClientBuilder.Create().UseRequestTimeout(TimeSpan.FromSeconds(options.Timeout));
        if (options.PortableOnly)
            builder.UseProtocol(static protocol => protocol.RequirePortableWireProfile = true);
        var endpoint = options.Endpoint!;
        var ip = endpoint.Address.ToString();
        var port = endpoint.Port;
        if (options.TlsHost is { } host)
            builder.UseTcp(ip, port, new SslClientAuthenticationOptions { TargetHost = host });
        else
            builder.UseTcp(ip, port);
        if (options.AuthEnv is { } variable)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(value))
                throw new UsageException("The specified authentication environment variable is empty or unset.");
            ReadOnlyMemory<byte> bytes = Encoding.UTF8.GetBytes(value);
            builder.UseAuthenticator(SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult(bytes)));
        }
        return builder.BuildSchemaOnlyClient();
    }

    private static async Task<SharpLinkContractSchema> ReadSchemaAsync(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        if (file.Length > new SharpLinkSchemaValidationOptions().MaxSchemaBytes)
            throw new InvalidDataException("Schema file exceeds the size limit.");
        var bytes = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(bytes, ct);
        return SharpLinkSchemaCodec.Decode(bytes);
    }

    private static async Task WriteAsync(string value, Options options, TextWriter output, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (options.Output is null)
        {
            await output.WriteAsync(value.AsMemory(), ct);
            return;
        }

        var destination = Path.GetFullPath(options.Output);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (file)
                await file.WriteAsync(Encoding.UTF8.GetBytes(value), ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, options.Force);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private sealed class UsageException(string message) : Exception(message);

    private sealed record Options(
        string Command, IPEndPoint? Endpoint, string? Contract, string? Method, string? SchemaFile,
        string? Output, bool Force, bool Assembly, bool PortableOnly, string? AuthEnv, string? TlsHost,
        string? Json, string? Streams, int Timeout)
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
                var flag = arg is "--force" or "--assembly" or "--portable-only";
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
            IPEndPoint? endpoint = null;
            if (positional.Count != expected ||
                (offline is not null && (command != "pull" || portableOnly ||
                    values.ContainsKey("--auth-env") || values.ContainsKey("--tls"))) ||
                (values.ContainsKey("--assembly") && (command != "pull" || offline is not null)) ||
                (values.ContainsKey("--force") && !values.ContainsKey("--output")) ||
                (values.ContainsKey("--output") && command is not ("pull" or "get")) ||
                (command != "call" && (values.ContainsKey("--json") || values.ContainsKey("--streams"))) ||
                (offline is null && (!IPEndPoint.TryParse(positional[1], out endpoint) || endpoint.Port == 0)) ||
                (values.TryGetValue("--timeout", out var seconds) &&
                    (!int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out timeout) ||
                    timeout is < 1 or > 86400)))
                throw new UsageException("Invalid arguments.");

            return new Options(command!, endpoint, positional.ElementAtOrDefault(2), positional.ElementAtOrDefault(3),
                offline, values.GetValueOrDefault("--output"), values.ContainsKey("--force"),
                values.ContainsKey("--assembly"), portableOnly, values.GetValueOrDefault("--auth-env"),
                values.GetValueOrDefault("--tls"), values.GetValueOrDefault("--json"),
                values.GetValueOrDefault("--streams"), timeout);
        }
    }
}
