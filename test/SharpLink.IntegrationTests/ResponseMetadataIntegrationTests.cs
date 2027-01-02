using System.Collections.Concurrent;

namespace SharpLink.IntegrationTests;

public sealed class ResponseMetadataIntegrationTests
{
    [Test]
    public async Task NativePeerPublishesErrorHeadersAndTrailersToTheirOwnObservation()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-error-meta-" + Guid.NewGuid().ToString("N");
        var stage = new ObserveResponses();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registered = await server.CreateServiceAsync<IResponseMetadataProbe>(
            new Probe("错误"), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("peer", pipe).AllowAnonymous("peer").Build();
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around(stage)], outbound: true,
            cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.ConnectAsync("peer", ct);
        var proxy = peer.GetProxy<IResponseMetadataProbe>();
        try
        {
            await proxy.EchoAsync(3).AsTask().WaitAsync(ct);
            throw new InvalidOperationException("Expected the unary application error.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.InvalidArgument) { }
        var unary = stage.Take();
        Require(unary.ResponseHeaders?[0].Value == "错误" && unary.ResponseTrailers is null);
        var prefix = new List<int>();
        try
        {
            await foreach (var item in proxy.DownloadAsync().WithCancellation(ct)) prefix.Add(item);
            throw new InvalidOperationException("Expected the stream application error.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.InvalidArgument) { }
        Require(prefix.SequenceEqual([11, 22]));
        var stream = stage.Take();
        Require(stream.ResponseTrailers?[0].Value == "错误" && stream.ResponseHeaders is null);
        await proxy.AcknowledgeAsync().AsTask().WaitAsync(ct);
        Require(stage.Take().ResponseHeaders?[0].Value == "ack" && peer.IsActive);
    }

    [Test]
    public async Task MetadataFollowsTheCompletedRequestAcrossSuspensionAckAndStreamEof()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var service = new Probe();
        var stage = new ObserveResponses();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseProtocol(static options => options.MaxMetadataBytes = 128)
            .AddService<IResponseMetadataProbe>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(token);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .AddInterceptor(stage).UseRequestTimeout().Build();
        await client.ConnectAsync(token);
        var proxy = client.GetProxy<IResponseMetadataProbe>();

        var first = proxy.EchoAsync(1).AsTask();
        SharpLinkInvocationObservation held;
        try
        {
            if (await Task.WhenAny(first, service.Entered.Task).WaitAsync(token) == first)
                await first;
            held = stage.Take();
            Require(await proxy.EchoAsync(2).AsTask().WaitAsync(token) == 2);
            var other = stage.Take();
            Require(other.ResponseHeaders?[0].Value == "reply-2" && held.ResponseHeaders is null);
        }
        finally { service.Release.TrySetResult(); }
        Require(await first.WaitAsync(token) == 1 && held.ResponseHeaders?[0].Value == "reply-1");

        await proxy.AcknowledgeAsync();
        var ack = stage.Take();
        Require(ack.ResponseHeaders?[0].Value == "ack" && ack.ResponseTrailers is null);

        var items = new List<int>();
        await foreach (var item in proxy.DownloadAsync().WithCancellation(token))
            items.Add(item);
        var stream = stage.Take();
        Require(items.SequenceEqual(new[] { 11, 22 }) && stream.ResponseTrailers?[0].Value == "done");
        Require(stream.ResponseHeaders is null && held.ResponseHeaders?[0].Value == "reply-1");

        try
        {
            _ = await proxy.EchoAsync(-1);
            throw new InvalidOperationException("Oversized response headers were accepted.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted) { }
        Require(stage.Take().ResponseHeaders is null);
        Require(await proxy.EchoAsync(0) == 0 && stage.Take().ResponseHeaders is null);

        // No observation was requested. The metadata still has to be removed before decoding.
        stage.Enabled = false;
        Require(await proxy.EchoAsync(3) == 3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ErrorTerminalsPreserveMetadataWithinTheUtf8Limit(bool oversized)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = guard.Token;
        var stage = new ObserveResponses();
        // One count byte, key length + "tag", value length and four 3-byte characters.
        var text = oversized ? "错误信息!" : "错误信息";
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseProtocol(static options => options.MaxMetadataBytes = 18)
            .AddService<IResponseMetadataProbe>(new Probe(text));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(token);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .AddInterceptor(stage).UseRequestTimeout().Build();
        await client.ConnectAsync(token);
        var proxy = client.GetProxy<IResponseMetadataProbe>();
        var code = oversized ? SharpLinkErrorCode.ResourceExhausted : SharpLinkErrorCode.InvalidArgument;
        var expected = oversized ? null : text;
        try
        {
            await proxy.EchoAsync(2).AsTask().WaitAsync(token);
            throw new InvalidOperationException("Expected a unary error.");
        }
        catch (SharpLinkException error) when (error.Code == code) { }
        var unary = stage.Take();
        Require(unary.ResponseHeaders?[0].Value == expected && unary.ResponseTrailers is null);
        try
        {
            await foreach (var _ in proxy.DownloadAsync().WithCancellation(token)) { }
            throw new InvalidOperationException("Expected a stream error.");
        }
        catch (SharpLinkException error) when (error.Code == code) { }
        var stream = stage.Take();
        Require(stream.ResponseTrailers?[0].Value == expected && stream.ResponseHeaders is null);

        await proxy.AcknowledgeAsync();
        Require(stage.Take().ResponseHeaders?[0].Value == "ack");
    }

    [Test]
    public async Task ReverseClientObservesErrorHeadersTrailersAndFollowingAck()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = new ObserveResponses();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddPeerInterceptor(stage)
            .OnPeerConnected(ready.CapturePeer);
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseRequestTimeout().UseTcp("127.0.0.1", port)
            .AddService<IResponseMetadataProbe>(new Probe("reverse-error")).Build();
        await client.ConnectAsync(ct);
        var proxy = (await ready.Task.WaitAsync(ct)).GetProxy<IResponseMetadataProbe>();
        try
        {
            await proxy.EchoAsync(2).AsTask().WaitAsync(ct);
            throw new InvalidOperationException("Expected a reverse unary error.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.InvalidArgument) { }
        var unary = stage.Take();
        Require(unary.ResponseHeaders?[0].Value == "reverse-error" && unary.ResponseTrailers is null);
        try
        {
            await foreach (var _ in proxy.DownloadAsync().WithCancellation(ct)) { }
            throw new InvalidOperationException("Expected a reverse stream error.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.InvalidArgument) { }
        var stream = stage.Take();
        Require(stream.ResponseTrailers?[0].Value == "reverse-error" && stream.ResponseHeaders is null);
        await proxy.AcknowledgeAsync().AsTask().WaitAsync(ct);
        var ack = stage.Take();
        Require(ack.ResponseHeaders?[0].Value == "ack" && ack.ResponseTrailers is null);
    }

    private sealed class ObserveResponses : ISharpLinkInterceptor
    {
        private readonly ConcurrentQueue<SharpLinkInvocationObservation> _calls = new();
        internal bool Enabled = true;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            if (Enabled)
                _calls.Enqueue(next.Observe());
            return next.InvokeAsync(request, Label("request"));
        }

        internal SharpLinkInvocationObservation Take()
            => _calls.TryDequeue(out var observed) ? observed :
                throw new InvalidOperationException("Missing invocation observation.");
    }

    private sealed class Probe(string? errorLabel = null) : IResponseMetadataProbe
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<int> EchoAsync(int value, SharpLinkCallContextValue context = default)
        {
            Require(context.Metadata?[0].Value == "request");
            if (value == 1)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
            if (errorLabel is not null)
            {
                context.SetResponseHeaders(Label(errorLabel));
                throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "probe");
            }
            if (value != 0)
                context.SetResponseHeaders(Label(value < 0 ? new string('x', 256) : $"reply-{value}"));
            return value;
        }

        public ValueTask AcknowledgeAsync(SharpLinkCallContextValue context = default)
        {
            context.SetResponseHeaders(Label("ack"));
            return ValueTask.CompletedTask;
        }

        public async IAsyncEnumerable<int> DownloadAsync(SharpLinkCallContextValue context = default)
        {
            yield return 11;
            await Task.Yield();
            yield return 22;
            context.SetResponseTrailers(Label(errorLabel ?? "done"));
            if (errorLabel is not null)
                throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "probe");
        }
    }

    private static SharpLinkMetadata Label(string value) => new(new KeyValuePair<string, string>("tag", value));

    private static void Require(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException(expression);
    }
}

[RpcContract]
public interface IResponseMetadataProbe : IService
{
    [NonCancellable]
    ValueTask<int> EchoAsync(int value, SharpLinkCallContextValue context = default);
    [NonCancellable]
    ValueTask AcknowledgeAsync(SharpLinkCallContextValue context = default);
    [NonCancellable]
    IAsyncEnumerable<int> DownloadAsync(SharpLinkCallContextValue context = default);
}
