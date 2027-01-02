using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public Task DuplexCancellationWhileLastInputCreditIsFlushing(bool delivered, bool byId)
        => ReplayLastInputCreditAsync(delivered, byId, success: false);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task DuplexCompletionAfterLastInputCreditWinsAgainstLateCancellation(bool byId)
        => ReplayLastInputCreditAsync(delivered: true, byId, success: true);

    private static async Task ReplayLastInputCreditAsync(bool delivered, bool byId, bool success)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new NodeV5Tests.JsonCreditEndpoint();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var registration = await node.CreateServiceAsync<INodeV5OutputLifecycle>(service, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            StreamWindow = 1,
            MaxActiveStreams = 1,
            MaxBufferedStreamBytes = 2 * sizeof(int),
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService(registration, "json");
        gateway.RegisterService<IJsonGateway>(new JsonGateway());

        var received = Channel.CreateBounded<JsonElement>(8);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var grants = 0;
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "input-credit", null, send: WriteAsync);
        // Each MoveNext follows dispatch of the previous frame on the real session reader.
        await using var input = ClientAsync().GetAsyncEnumerator();
        await session.RunAsync(async _ => await input.MoveNextAsync() ? Encoding.UTF8.GetBytes(input.Current) : null, ct);
        Check(grants == 2 && !received.Reader.TryPeek(out _));
        Check(Active(session).IsEmpty && ActiveStreams(session) == 0 && session.BufferedStreamBytes == 0);
        service.Verify(success);

        async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            var frame = Parse(bytes);
            frame.TryGetProperty("method", out var method);
            var last = method.ValueKind == JsonValueKind.String && method.ValueEquals("$/stream/credit") &&
                frame.GetProperty("params").GetProperty("slot").ValueEquals("right") && ++grants == 2;
            if (last && !delivered) await HoldAsync(token);
            Check(received.Writer.TryWrite(frame));
            if (last && delivered) await HoldAsync(token);
            if (success && method.ValueKind == JsonValueKind.String && method.ValueEquals("$/stream/complete"))
                await finish.Task.WaitAsync(token);
        }

        Task HoldAsync(CancellationToken token)
        {
            held.SetResult();
            return resume.Task.WaitAsync(token);
        }

        ValueTask<JsonElement> ReadAsync() => received.Reader.ReadAsync(ct);

        async IAsyncEnumerable<string> ClientAsync()
        {
            const string grant = """{"jsonrpc":"2.0","method":"$/stream/credit","params":{"call":"d:1","slot":"right","credit":1}}""";
            const string credit = """{"jsonrpc":"2.0","method":"$/stream/credit","params":{"call":"d:1","slot":"$out","credit":1}}""";
            const string cancel = """{"jsonrpc":"2.0","method":"$/stream/cancel","params":{"call":"d:1"}}""";
            const string third = """{"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:1","slot":"right","seq":2,"data":99}}""";
            yield return FlowCapabilities;
            CheckOutputCapabilities(await ReadAsync());
            yield return """
                {"jsonrpc":"2.0","id":8,"method":"INodeV5OutputLifecycle.JoinAsync","params":{},"_meta":{"streams":{"version":1,"call":"d:1","inputs":["right","left"],"outputCredit":1}}}
                """;
            CheckEnvelope(await ReadAsync(), """
                {"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"d:1","inputCredit":{"left":1,"right":1}}}
                """);
            yield return """{"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:1","slot":"left","seq":0,"data":40}}""";
            yield return """{"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:1","slot":"left","count":1}}""";
            yield return """{"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:1","slot":"right","seq":0,"data":2}}""";
            // The pending right read and the first output consume independent windows.
            var pair = new[] { await ReadAsync(), await ReadAsync() };
            CheckEnvelope(pair.Single(f => f.GetProperty("method").ValueEquals("$/stream/credit")), grant);
            CheckEnvelope(pair.Single(f => f.GetProperty("method").ValueEquals("$/stream/item")), """
                {"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:1","slot":"$out","seq":0,"data":42}}
                """);
            yield return """{"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:1","slot":"right","seq":1,"data":3}}""";
            yield return credit;
            CheckEnvelope(await ReadAsync(), """
                {"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:1","slot":"$out","seq":1,"data":3}}
                """);
            await held.Task.WaitAsync(ct);
            Check(session.BufferedStreamBytes == 0 && ActiveStreams(session) == 1 && Active(session).Count == 1);
            if (delivered) CheckEnvelope(await ReadAsync(), grant);
            Check(!received.Reader.TryPeek(out _) && !service.Cancelled.Task.IsCompleted);
            if (success)
            {
                yield return """{"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:1","slot":"right","count":2}}""";
                resume.SetResult();
                Check(OutputParams(await ReadAsync(), "complete", "d:1").GetProperty("count").GetInt32() == 2);
                // Finish won, but the writer still owns the completion and the ID is live.
                Check(Active(session).Count == 1);
                yield return byId ? Cancel : cancel;
                Check(!service.Cancelled.Task.IsCompleted);
                finish.SetResult();
                CheckOutputResult(await ReadAsync(), 8, "d:1", 2);
            }
            else
            {
                if (delivered)
                {
                    // Spend the grant before cancelling. The pending read cannot consume this item.
                    yield return third;
                    Check(session.BufferedStreamBytes == sizeof(int));
                }
                yield return byId ? Cancel : cancel;
                await service.Cancelled.Task.WaitAsync(ct);
                while (!Active(session).IsEmpty) await Task.Delay(1, ct);
                Check(session.BufferedStreamBytes == 0 && !received.Reader.TryPeek(out _));
                Check(ActiveStreams(session) == 1 && node.AdmissionSnapshot.Active == 1 && !service.Disposed);
                resume.SetResult();
                if (!delivered) CheckEnvelope(await ReadAsync(), grant);
                var error = await ReadAsync();
                Check(error.GetProperty("id").GetInt32() == 8 && Error(error) == -32001 && !error.TryGetProperty("result", out _));
            }

            // Late frames must not restart the producer or emit another terminal.
            yield return third;
            yield return credit;
            yield return byId ? cancel : Cancel;
            while (Volatile.Read(ref ActiveStreams(session)) != 0 || node.AdmissionSnapshot.Active != 0)
                await Task.Delay(1, ct);
            Check(node.AdmissionSnapshot.Queued == 0 && session.BufferedStreamBytes == 0);
            await CheckAdmissionReleasedAsync(gateway, ct);
            yield return Add;
            CheckEnvelope(await ReadAsync(), """{"jsonrpc":"2.0","id":1,"result":42}""");
        }
    }
}

public sealed partial class NodeV5Tests
{
    // Share the native generated/interpreted/Emit service and per-slot lifecycle counters.
    internal sealed class JsonCreditEndpoint : INodeV5OutputLifecycle
    {
        private readonly CreditEndpoint _endpoint = new();
        internal readonly TaskCompletionSource Cancelled = CreditSignal();
        internal bool Disposed => _endpoint.Output.Disposing.Task.IsCompleted;

        public IAsyncEnumerable<int> RangeAsync(int count, CancellationToken token) => throw new NotSupportedException();

        public IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right, CancellationToken token)
        {
            // The handler is blocked in the writer, so observe its own token before resuming.
            token.Register(() => Cancelled.TrySetResult());
            return _endpoint.JoinAsync(left, right, token);
        }

        internal void Verify(bool success)
        {
            Check(Disposed && Cancelled.Task.IsCompleted == !success, "Unexpected gateway handler lifetime.");
            _endpoint.Left.Verify(1, 1, 0);
            _endpoint.Right.Verify(2, success ? 1 : 0, success ? 0 : 1);
            _endpoint.Output.Verify(2, success ? 1 : 0, success ? 0 : 1);
        }
    }
}
