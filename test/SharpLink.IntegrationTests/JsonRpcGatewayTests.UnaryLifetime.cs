using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    private sealed class HeldUnary(CancellationToken guard) : IJsonQuotaProbe, IDisposable
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls, Disposals;
        internal CancellationToken Seen;

        internal void Block()
        {
            Entered.SetResult();
            Release.Task.Wait(guard);
        }

        public ValueTask<int> Hold(int id, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Seen = cancellationToken;
            Block();
            throw new InvalidOperationException("Late synchronous service failure.");
        }

        public void Dispose() => Interlocked.Increment(ref Disposals);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UnaryTerminalPrecedesBlockedFactoryOrMethodExit(bool factory, bool deadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new HeldUnary(ct);
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var registration = await node.CreateServiceAsync<IJsonQuotaProbe>(_ =>
        {
            if (factory) service.Block();
            return service;
        }, RpcLifetime.Call, Expose.On("json"), ct);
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
        async Task<JsonElement> ReadAsync(CancellationToken token)
            => Parse(Encoding.UTF8.GetBytes((await reader.ReadLineAsync(token))!));
        try
        {
            var budget = deadline ? 750 : 10000;
            await SendAsync($$$"""
                {"jsonrpc":"2.0","id":8,"method":"IJsonQuotaProbe.Hold","params":[1],"_meta":{"timeoutMs":{{{budget}}} }}
                """);
            await service.Entered.Task.WaitAsync(ct);
            var retired = await registration.RemoveServiceAsync(cancellationToken: ct);
            if (!deadline) await SendAsync(Cancel);
            // Cancel the physical read on failure before disposing its pipe.
            using var response = CancellationTokenSource.CreateLinkedTokenSource(ct);
            response.CancelAfter(TimeSpan.FromSeconds(4));
            var terminal = await ReadAsync(response.Token);
            Check(terminal.GetProperty("id").GetInt32() == 8 && Error(terminal) == (deadline ? -32002 : -32001));
            Check(factory || service.Seen.IsCancellationRequested);
            Check(node.AdmissionSnapshot.Active == 1 && !retired.Retirement.WhenReleased.IsCompleted);
            Check(service.Disposals == 0 && Error(await CallAsync(gateway, Add)) == -32004);
            service.Release.SetResult();
            await retired.Retirement.WhenReleased.WaitAsync(ct);
            await CheckAdmissionReleasedAsync(gateway, ct);
            Check(node.AdmissionSnapshot.Active == 0 && service.Disposals == 1 && service.Calls == (factory ? 0 : 1));
            await SendAsync(Add);
            CheckEnvelope(await ReadAsync(ct), """{"jsonrpc":"2.0","id":1,"result":42}""");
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
    public async Task SynchronouslyBlockedBinaryHandlerCannotHoldTheBatchPastItsDeadline()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static policy => policy.Global.UseConcurrency(2)
        });
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var schema = new SharpLinkContractSchema("Values", "1", 11, [], [new("Hold", 21, 31, -1, -1)]);
        gateway.RegisterContract(schema, new Dictionary<string,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>>
        {
            ["Hold"] = (_, _) =>
            {
                entered.SetResult();
                release.Task.Wait(ct);
                return default;
            }
        });
        const string hold = """{"jsonrpc":"2.0","id":8,"method":"Values.Hold","_meta":{"timeoutMs":750}}""";
        var batch = Task.Run(() => CallAsync(gateway, $"[{hold},{Add}]"), ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            var replies = await batch.WaitAsync(TimeSpan.FromSeconds(4), ct);
            Check(replies.GetArrayLength() == 2 && replies[0].GetProperty("id").GetInt32() == 8);
            Check(Error(replies[0]) == -32002 && replies[1].GetProperty("result").GetInt32() == 42);
        }
        finally { release.TrySetResult(); }
    }
}
