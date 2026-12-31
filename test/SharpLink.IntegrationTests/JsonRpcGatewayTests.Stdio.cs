using System.Text;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PublishedStreamTerminalReturnsAdmissionBeforeFlushCompletes(bool failed)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            StreamWindow = 1,
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(2)
        });
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        gateway.RegisterService<IJsonResponses>(new NullResponses());
        var request = failed
            ? """{"jsonrpc":"2.0","id":7,"method":"IJsonResponses.RequiredItemsAsync","_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}"""
            : OpenRange(7, 1, 1);
        var terminalIndex = failed ? 3 : 4;
        using var output = new PausedFrameOutput(terminalIndex + 1);
        using var input = new FollowTerminalInput(FlowCapabilities + "\n" + request, output);
        await gateway.RunStdioAsync(input, output, cancellationToken: guard.Token);

        var frames = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Parse(Encoding.UTF8.GetBytes(line))).ToArray();
        Check(frames.Length == terminalIndex + 3);
        CheckOutputCapabilities(frames[0]);
        CheckAcceptedOutput(frames[1], "d:1");
        Check(OutputParams(frames[2], "item", "d:1").GetProperty("seq").GetInt32() == 0);
        if (failed) Check(frames[3].GetProperty("id").GetInt32() == 7 && Error(frames[3]) != 0);
        else
        {
            Check(OutputParams(frames[3], "complete", "d:1").GetProperty("count").GetInt32() == 1);
            CheckOutputResult(frames[4], 7, "d:1", 1);
        }
        var replies = frames.Skip(terminalIndex + 1).ToDictionary(frame => frame.GetProperty("id").GetInt32());
        Check(Error(replies[8]) == -32001);
        Check(replies[1].GetProperty("result").GetInt32() == 42);
    }

    private sealed class FollowTerminalInput(string request, PausedFrameOutput output) : MemoryStream
    {
        private int _reads;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty) return 0;
            switch (++_reads)
            {
                case 1:
                    return Encoding.UTF8.GetBytes(request + "\n", buffer.Span);
                case 2:
                    await output.FrameWritten.Task.WaitAsync(cancellationToken);
                    // Hold one permit until Add has been dispatched. Both must fit while the
                    // preceding stream's terminal frame is visible but its flush is suspended.
                    return Encoding.UTF8.GetBytes($"{Wait}\n{Add}\n{Cancel}\n", buffer.Span);
                default:
                    output.Resume.TrySetResult();
                    return 0;
            }
        }
    }

    [Test]
    public async Task StdioDiscoveryRequiresIdentityOrExplicitLocalTrustAndStillChecksPolicies()
    {
        await VerifyAsync(false, null, -32005);
        await VerifyAsync(false, SharpLinkAuthenticationResult.Success, -32005);
        await VerifyAsync(false, SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("alice")), 0);
        await VerifyAsync(true, null, 0);
        await VerifyAsync(true, null, -32007, allow: false);

        static async Task VerifyAsync(bool trust, SharpLinkAuthenticationResult? auth, int code, bool allow = true)
        {
            await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
            {
                EnableSchemaIntrospection = true,
                TrustStdioForSchemaIntrospection = trust,
                Authenticator = auth is { } result
                    ? SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(result)) : null,
                Authorize = (_, method) => allow || method == "IJsonGateway.AddAsync"
            });
            gateway.RegisterService<IJsonGateway>(new JsonGateway());
            const string list = """{"jsonrpc":"2.0","id":6,"method":"sharplink.schema.list"}""";
            using var input = new MemoryStream(Encoding.UTF8.GetBytes($"[{Schema},{list},{Add}]"));
            using var output = new MemoryStream();
            await gateway.RunStdioAsync(input, output);
            var replies = Parse(output.ToArray());
            Check(replies.GetArrayLength() == 3 && replies[2].GetProperty("result").GetInt32() == 42);
            if (code == 0)
            {
                Check(replies[0].GetProperty("result").ValueKind == System.Text.Json.JsonValueKind.Object);
                Check(replies[1].GetProperty("result")[0].ValueEquals(nameof(IJsonGateway)));
            }
            else Check(Error(replies[0]) == code && Error(replies[1]) == code);
        }
    }

    [Test]
    public async Task ContentLengthHandlesFragmentedUtf8AndRecoversAfterBadJson()
    {
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            StdioFraming = JsonRpcStdioFraming.ContentLength
        });
        var service = new JsonGateway();
        gateway.RegisterService<IJsonGateway>(service);
        var label = Label.Replace("abc", "报价", StringComparison.Ordinal);
        var requests = Frame("{") + Frame(Notify) + Frame(label) + Frame(Add);
        using var input = new FragmentedInput(Encoding.UTF8.GetBytes(requests));
        using var output = new MemoryStream();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await gateway.RunStdioAsync(input, output, cancellationToken: guard.Token);

        Check(input.CanRead && output.CanWrite && service.Observed == 35);
        var replies = ReadFrames(output.ToArray()).Select(static frame => Parse(frame)).ToArray();
        Check(replies.Length == 3 && replies.Count(reply => reply.TryGetProperty("error", out _)
            && Error(reply) == -32700) == 1);
        Check(replies.Single(reply => reply.GetProperty("id").GetRawText() == "2")
            .GetProperty("result").GetString() == "报价/7//");
        Check(replies.Single(reply => reply.GetProperty("id").GetRawText() == "1")
            .GetProperty("result").GetInt32() == 42);

        static string Frame(string body)
            => $"Content-Type: application/vscode-jsonrpc; charset=utf-8\r\ncontent-length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
    }

    private sealed class FragmentedInput(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken);
    }

    private static List<byte[]> ReadFrames(byte[] bytes)
    {
        var messages = new List<byte[]>();
        var remaining = bytes.AsSpan();
        while (!remaining.IsEmpty)
        {
            var separator = remaining.IndexOf("\r\n\r\n"u8);
            Check(separator > 0 && remaining.StartsWith("Content-Length: "u8));
            var length = int.Parse(remaining["Content-Length: ".Length..separator],
                System.Globalization.CultureInfo.InvariantCulture);
            remaining = remaining[(separator + 4)..];
            messages.Add(remaining[..length].ToArray());
            remaining = remaining[length..];
        }
        return messages;
    }

    [Test]
    public async Task ContentLengthRejectsInvalidOrOversizedFramesBeforeDispatch()
    {
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            StdioFraming = JsonRpcStdioFraming.ContentLength,
            MaxJsonPayloadBytes = 128
        });
        var service = new JsonGateway();
        gateway.RegisterService<IJsonGateway>(service);
        await RejectAsync("Content-Length: 100\r\n\r\n" + Add);
        await RejectAsync("Content-Length: 10\r\n");
        await RejectAsync("Content-Length: 0\r\n\r\n");
        await RejectAsync("Content-Length: +1\r\n\r\n{");
        await RejectAsync("Content-Length: 1\r\nContent-Length: 1\r\n\r\n{");
        await RejectAsync("X-Test: ignored\r\n\r\n" + Add);
        await RejectAsync("Content-Length: 129\r\n\r\n", SharpLinkErrorCode.ResourceExhausted);
        await RejectAsync(new string('x', 8192), SharpLinkErrorCode.ResourceExhausted);
        Check(service.AddCalls == 0);

        async Task RejectAsync(string frame, SharpLinkErrorCode expected = SharpLinkErrorCode.ProtocolViolation)
        {
            using var input = new MemoryStream(Encoding.ASCII.GetBytes(frame));
            using var output = new MemoryStream();
            try { await gateway.RunStdioAsync(input, output); }
            catch (SharpLinkException failure) when (failure.Code == expected)
            {
                Check(input.CanRead && output.CanWrite && output.Length == 0);
                return;
            }
            throw new InvalidOperationException("Expected the stdio session to reject invalid framing.");
        }
    }

    [Test]
    public async Task DefaultNdjsonExcludesBothCrAndLfFromThePayloadLimit()
    {
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            MaxJsonPayloadBytes = Encoding.UTF8.GetByteCount(Add)
        });
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        using var input = new FragmentedInput(Encoding.UTF8.GetBytes(Add + "\r\n"));
        using var output = new MemoryStream();
        await gateway.RunStdioAsync(input, output);
        Check(Parse(output.ToArray()).GetProperty("result").GetInt32() == 42);
    }
}
