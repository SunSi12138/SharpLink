using System.Diagnostics;
using DemoBase;
using SharpLink.Abstractions;
using SharpLink.Sdk;

if (args is ["--verify-single-none"])
{
    await SingleNoneVerification.RunAsync();
    return;
}

var activityNames = new List<string>();
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name.StartsWith("SharpLink", StringComparison.Ordinal),
    Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
    ActivityStopped = activity => activityNames.Add($"{activity.Source.Name}:{activity.DisplayName}")
};
ActivitySource.AddActivityListener(listener);

var clientInterceptor = new ConsoleClientInterceptor();
var serverInterceptor = new ConsoleServerInterceptor();
var port = DemoStream.GetFreePort();
using var app = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var server = DemoTcp.CreateServer<IObservedService, ObservedService>(port,
    builder => builder.AddInterceptor(serverInterceptor));
var serverTask = DemoTcp.StartServerAsync(server, app.Token);
var client = DemoTcp.CreateClient(port, builder => builder.AddInterceptor(clientInterceptor));

try
{
    var proxy = client.CreateProxy<IObservedService>();
    await client.ConnectAsync(app.Token);
    await proxy.PrepareAsync(TimeSpan.FromSeconds(5), app.Token);
    var value = await proxy.Service.AddAsync(20, 22, app.Token);
    Console.WriteLine($"result={value}, client={clientInterceptor.LastStatus}, server={serverInterceptor.LastStatus}");
    Console.WriteLine(string.Join(Environment.NewLine, activityNames));
    if (value != 42 || activityNames.Count < 2)
        throw new InvalidOperationException("Interceptor or ActivitySource evidence was incomplete.");
}
finally
{
    await DemoTcp.ShutdownAsync(app, serverTask, client, server);
}

[RpcContract]
public interface IObservedService : IService
{
    ValueTask<int> AddAsync(int left, int right, CancellationToken cancellationToken);
}

[RpcService]
public sealed class ObservedService : IObservedService
{
    public ValueTask<int> AddAsync(int left, int right, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(left + right);
    }
}

public sealed class ConsoleClientInterceptor : ISharpLinkInterceptor
{
    public SharpLinkInvocationStatus LastStatus { get; private set; }

    public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
    {
        var observation = next.Observe();
        var metadata = new SharpLinkMetadata(
            new KeyValuePair<string, string>("demo", "interceptor"));
        var result = await next.InvokeAsync(request, metadata);
        LastStatus = observation.Status;
        return result;
    }
}

public sealed class ConsoleServerInterceptor : ISharpLinkInterceptor
{
    public SharpLinkInvocationStatus LastStatus { get; private set; }

    public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
    {
        var observation = next.Observe();
        var result = await next.InvokeAsync(request);
        LastStatus = observation.Status;
        return result;
    }
}
