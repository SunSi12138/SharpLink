using System.Net;
using QuickStart.Contracts;
using SharpLink;
using SharpLink.Sdk;

[assembly: SharpLinkRpcContracts(typeof(IGreetingService))]

const int port = 50051;
var runOnce = args.Contains("--once", StringComparer.Ordinal);
var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

ConsoleCancelEventHandler cancelHandler = (_, e) =>
{
    e.Cancel = true;
    stopRequested.TrySetResult();
};
Console.CancelKeyPress += cancelHandler;

try
{
    await using var server = SharpLinkNode.CreateBuilder()
        .ListenTcp("greeting", IPAddress.Loopback, port)
        .AllowAnonymous("greeting")
        .Build();
    await using var service = await server.CreateServiceAsync<IGreetingService>(
        new GreetingService(), Expose.On("greeting"));
    await server.StartAsync();
    Console.WriteLine($"QUICKSTART_SERVER_READY tcp=127.0.0.1:{port}");

    if (runOnce)
        await QuickStartState.FirstCallCompleted.Task.WaitAsync(TimeSpan.FromSeconds(30));
    else
        await stopRequested.Task;
    await server.StopAsync(TimeSpan.FromSeconds(5));
    Console.WriteLine("QUICKSTART_SERVER_STOPPED");
}
finally
{
    Console.CancelKeyPress -= cancelHandler;
}

[RpcService]
public sealed class GreetingService : IGreetingService
{
    public ValueTask<GreetingReply> GreetAsync(
        GreetingRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reply = new GreetingReply { Message = $"Hello, {request.Name}!" };
        QuickStartState.FirstCallCompleted.TrySetResult();
        return ValueTask.FromResult(reply);
    }
}

internal static class QuickStartState
{
    internal static TaskCompletionSource FirstCallCompleted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
