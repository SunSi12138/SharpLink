using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface IJsonInboundLifetime : IService
{
    IAsyncEnumerable<int> Block(CancellationToken cancellationToken);

    [Oneway, NonCancellable]
    ValueTask Save(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y);
}

public sealed partial class JsonRpcGatewayTests
{
    private sealed class HeldIncoming(CancellationToken guard) : IJsonInboundLifetime
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<int> Saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Seen;

        public async IAsyncEnumerable<int> Block([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Seen = cancellationToken;
            Entered.SetResult();
            // Hold the first MoveNext synchronously, ignoring the call token.
            Release.Task.Wait(guard);
            await Task.Yield();
            yield return 1;
        }

        public async ValueTask Save(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y)
        {
            Entered.SetResult();
            await Release.Task.WaitAsync(guard);
            var sum = 0;
            await foreach (var item in x) sum += item;
            await foreach (var item in y) sum += item;
            Saved.SetResult(sum);
            throw new InvalidOperationException("Business failure after receiving the upload.");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StdioStreamTerminatesWhileTheFirstMoveIsSynchronouslyBlocked(bool deadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct);
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var registration = await node.CreateServiceAsync<IJsonInboundLifetime>(service, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService(registration, "json");
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var input = new Pipe();
        var output = new Pipe();
        using var reader = new StreamReader(output.Reader.AsStream());
        var server = gateway.RunStdioAsync(input.Reader.AsStream(), output.Writer.AsStream(), cancellationToken: ct);
        async Task SendAsync(string json) => await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), ct);
        async Task<JsonElement> ReadAsync() => Parse(Encoding.UTF8.GetBytes((await reader.ReadLineAsync(ct))!));
        await SendAsync(FlowCapabilities);
        CheckOutputCapabilities(await ReadAsync());
        try
        {
            var budget = deadline ? 500 : 10000;
            await SendAsync($$$"""
                {"jsonrpc":"2.0","id":8,"method":"IJsonInboundLifetime.Block","_meta":{"timeoutMs":{{{budget}}},"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1} }}
                """);
            CheckAcceptedOutput(await ReadAsync(), "d:1");
            await service.Entered.Task.WaitAsync(ct);
            var retired = await registration.ReplaceServiceAsync(new HeldIncoming(ct), cancellationToken: ct);
            if (!deadline) await SendAsync(Cancel);
            var terminal = await ReadAsync().WaitAsync(TimeSpan.FromSeconds(4), ct);
            Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == (deadline ? -32002 : -32001));
            Check(service.Seen.IsCancellationRequested && !retired.Retirement.WhenReleased.IsCompleted);
            Check(Error(await CallAsync(gateway, Add)) == -32004);
            service.Release.SetResult();
            await retired.Retirement.WhenReleased.WaitAsync(ct);
            await CheckAdmissionReleasedAsync(gateway, ct);
            await SendAsync(Add);
            CheckEnvelope(await ReadAsync(), """{"jsonrpc":"2.0","id":1,"result":42}""");
        }
        finally
        {
            service.Release.TrySetResult();
            await input.Writer.CompleteAsync();
            await server.WaitAsync(ct);
            await output.Writer.CompleteAsync();
        }
        Check(await reader.ReadLineAsync(ct) is null);
    }

    [Test]
    public async Task OneWayUploadRejectsAnInvalidCountBeforeReceipt()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService<IJsonFlow>(new JsonFlow());
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "invalid-count", null, send: (frame, _) =>
        {
            Check(Parse(frame).GetProperty("method").ValueEquals("$/stream/accepted"));
            accepted.SetResult();
            return default;
        });
        await NegotiateOutputAsync(session, ct);
        var result = session.DispatchAsync("""
            {"jsonrpc":"2.0","id":17,"method":"sharplink.stream.open","params":{"method":"IJsonFlow.Record"},"_meta":{"streams":{"version":1,"call":"d:7","inputs":["x"]}}}
            """u8.ToArray(), ct).AsTask();
        await accepted.Task.WaitAsync(ct);
        // No items preceded this complete, so its count of one must fail.
        Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(FlowEnd), ct) is null);
        var terminal = Parse((await result.WaitAsync(ct))!);
        Check(terminal.GetProperty("id").GetInt32() == 17 && Error(terminal) == -32602);
        Check(session.BufferedStreamBytes == 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OneWayUploadAcknowledgesLocalReceiptBeforeBusinessCompletion(bool buffered)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldIncoming(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(1)
        });
        gateway.RegisterService<IJsonInboundLifetime>(service);
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "receipt", null, send: (frame, _) =>
        {
            Check(Parse(frame).GetProperty("method").ValueEquals("$/stream/accepted"));
            accepted.SetResult();
            return default;
        });
        Task<byte[]?> DispatchAsync(string json) => session.DispatchAsync(Encoding.UTF8.GetBytes(json), ct).AsTask();
        await NegotiateOutputAsync(session, ct);
        var result = DispatchAsync("""
            {"jsonrpc":"2.0","id":17,"method":"sharplink.stream.open","params":{"method":"IJsonInboundLifetime.Save","params":{}},"_meta":{"streams":{"version":1,"call":"d:7","inputs":["x","y"]}}}
            """);
        try
        {
            await accepted.Task.WaitAsync(ct);
            await service.Entered.Task.WaitAsync(ct);
            if (buffered) Check(await DispatchAsync(FlowItem) is null);
            var end = buffered ? FlowEnd : FlowEnd.Replace("\"count\":1", "\"count\":0", StringComparison.Ordinal);
            Check(await DispatchAsync(end) is null);
            Check(!result.IsCompleted);
            if (!buffered) service.Release.SetResult();
            Check(await DispatchAsync("""
                {"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:7","slot":"y","count":0}}
                """) is null);
            var receipt = Parse((await result.WaitAsync(TimeSpan.FromSeconds(4), ct))!);
            CheckEnvelope(receipt, """{"jsonrpc":"2.0","id":17,"result":null}""");
            if (buffered)
            {
                Check(!service.Saved.Task.IsCompleted && session.BufferedStreamBytes > 0);
                Check(Error(await CallAsync(gateway, Add)) == -32004);
            }
        }
        finally { service.Release.TrySetResult(); }
        Check(await service.Saved.Task.WaitAsync(ct) == (buffered ? 3 : 0));
        await CheckAdmissionReleasedAsync(gateway, ct);
        Check(session.BufferedStreamBytes == 0);
    }
}
