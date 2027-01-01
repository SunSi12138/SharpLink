namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class ForwardUploadMetadata(SharpLinkMetadata? metadata) : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            if (context.Method.Kind == RpcMethodKind.ClientStreaming) _ = next.Observe();
            return next.InvokeAsync(request, metadata);
        }
    }

    [Test]
    [Arguments("replace")]
    [Arguments("clear")]
    [Arguments("wrap")]
    [Arguments("inner-stop")]
    [Arguments("outer-stop")]
    [Arguments("upload")]
    [Arguments("upload-clear")]
    [Arguments("oneway")]
    public async Task NodeMessageHooksSeeTheLastForwardedMetadata(string mode)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-stream-metadata-" + Guid.NewGuid().ToString("N");
        var business = new TypedShapeProbe();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<ITypedShapeProbe>(business, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        var requests = new List<string?>();
        var received = new List<string?>();
        var responses = new List<string?>();
        var final = mode is "clear" or "upload-clear" ? null : Label("final");
        await server.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.RequestMessages<int>((value, context) =>
        {
            received.Add(context.Call.Metadata?[0].Value);
            return value;
        })], cancellationToken: ct);
        SharpLinkInterceptorRegistration[] opening = mode is "upload" or "upload-clear" or "oneway"
            ? [SharpLinkInterceptorRegistration.Around(new ForwardUploadMetadata(final))]
            : [SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(Outer),
               SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(Inner)];
        await client.ReplaceInterceptorsAsync([
            .. opening,
            SharpLinkInterceptorRegistration.RequestMessages<int>((value, context) =>
            {
                requests.Add(context.Call.Metadata?[0].Value);
                return value;
            }),
            SharpLinkInterceptorRegistration.ResponseMessages<int>((value, context) =>
            {
                responses.Add(context.Call.Metadata?[0].Value);
                return value;
            })
        ], outbound: true, cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).CreateProxy<ITypedShapeProbe>(new() { Metadata = Label("original") });
        if (mode == "oneway")
        {
            await proxy.Service.TellInputAsync(10, Items());
            Check(await business.InputTold.Task.WaitAsync(ct) == 13, "OneWay lost its input.");
        }
        else if (mode is "upload" or "upload-clear")
        {
            Check(await proxy.Service.UploadSingleAsync(10, Items(), ct) == 13, "Upload lost its input.");
        }
        else
        {
            var output = new List<int>();
            await foreach (var value in proxy.Service.DuplexAsync(10, Items(), ct)) output.Add(value);
            if (mode is "inner-stop" or "outer-stop")
            {
                var label = mode == "inner-stop" ? "middle" : "original";
                Check(output.SequenceEqual([1, 2]) && responses.SequenceEqual([label, label]),
                    "Short-circuit output lost the metadata of the last stage reached.");
                Check(requests.Count == 0 && received.Count == 0 && business.DuplexStarts == 0,
                    "Short-circuit output started a wire call.");
                return;
            }
            Check(output.SequenceEqual([11, 12]) && business.DuplexStarts == 1, "Duplex did not run exactly once.");
            Check(responses.SequenceEqual([final?[0].Value, final?[0].Value]), "Output hooks saw stale metadata.");
        }
        Check(received.SequenceEqual([final?[0].Value, final?[0].Value]), "The peer saw stale metadata.");
        Check(requests.SequenceEqual(received), "Input hooks disagreed with the peer.");

        static SharpLinkMetadata Label(string value) => new(new KeyValuePair<string, string>("label", value));

        async ValueTask<IAsyncEnumerable<int>> Outer(int value, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next)
        {
            if (mode == "outer-stop") return Items();
            var source = await next.InvokeAsync(value, Label("middle"));
            Check(context.Call.Metadata?[0].Value == "original", "The outer snapshot was mutated.");
            return mode == "wrap" ? Wrap(source) : source;
        }

        async ValueTask<IAsyncEnumerable<int>> Inner(int value, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next)
        {
            await Task.Yield();
            Check(context.Call.Metadata?[0].Value == "middle", "The first replacement did not reach the inner stage.");
            if (mode == "inner-stop") return Items();
            _ = next.Observe();
            return await next.InvokeAsync(value, final);
        }

        static async IAsyncEnumerable<int> Items()
        {
            yield return 1;
            await Task.Yield();
            yield return 2;
        }

        static async IAsyncEnumerable<int> Wrap(IAsyncEnumerable<int> source,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            await foreach (var value in source.WithCancellation(token)) yield return value;
        }
    }
}
