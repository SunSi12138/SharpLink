using System.Runtime.CompilerServices;

namespace SharpLink.IntegrationTests;

public sealed partial class GlobalUnaryInterceptorTests
{
    [Test]
    [Arguments("replace")]
    [Arguments("clear")]
    [Arguments("wrap")]
    [Arguments("inner-stop")]
    [Arguments("outer-stop")]
    public async Task DuplexMessageHooksSeeMetadataForwardedByAroundStages(string mode)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var requests = new List<string?>();
        var received = new List<string?>();
        var responses = new List<string?>();
        var business = new TypedShapeProbe();
        var sb = SharpLinkServerBuilder.Create().ReplaceService<ITypedShapeProbe>(business)
            .AddInterceptor(SharpLinkInterceptorRegistration.RequestMessages<int>((item, context) =>
            {
                received.Add(context.Call.Metadata?[0].Value);
                return item;
            }));
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .AddInterceptor(SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(Outer))
            .AddInterceptor(SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(Inner))
            .AddInterceptor(SharpLinkInterceptorRegistration.RequestMessages<int>((item, context) =>
            {
                requests.Add(context.Call.Metadata?[0].Value);
                return item;
            }))
            .AddInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>((item, context) =>
            {
                responses.Add(context.Call.Metadata?[0].Value);
                return item;
            }));
        ConnectTransports(sb, cb, sharedMemory: false);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ITypedShapeProbe>(new RpcProxyOptions { Metadata = Label("original") });
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        var output = await ReadItemsAsync(proxy.Service.DuplexAsync(10, Items(1, 2), guard.Token), guard.Token);
        var expected = mode switch
        {
            "outer-stop" => "original",
            "inner-stop" => "middle",
            "clear" => null,
            _ => "final"
        };
        if (mode is "inner-stop" or "outer-stop")
        {
            Check(output.SequenceEqual([41, 42]) && requests.Count == 0 && received.Count == 0 && business.DuplexStarts == 0,
                "a local output must not consume the input or start the remote call");
        }
        else
        {
            Check(output.SequenceEqual([11, 12]) && business.DuplexStarts == 1, "the duplex call ran once");
            Check(requests.SequenceEqual([expected, expected]) && received.SequenceEqual([expected, expected]),
                "both input hooks see the final metadata on each transported item");
        }
        Check(responses.SequenceEqual([expected, expected]), "each output hook sees the last forwarded metadata");

        static SharpLinkMetadata Label(string value) => new(new KeyValuePair<string, string>("label", value));

        async ValueTask<IAsyncEnumerable<int>> Outer(int seed, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next)
        {
            Check(context.Call.Metadata?[0].Value == "original", "the outer stage enters with proxy metadata");
            if (mode == "outer-stop")
                return Items(41, 42);
            var source = await next.InvokeAsync(seed, Label("middle"));
            Check(context.Call.Metadata?[0].Value == "original", "the outer context remains a snapshot");
            return mode == "wrap" ? Wrap(source) : source;
        }

        async ValueTask<IAsyncEnumerable<int>> Inner(int seed, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next)
        {
            await Task.Yield();
            Check(context.Call.Metadata?[0].Value == "middle", "the inner stage sees the outer replacement");
            if (mode == "inner-stop")
                return Items(41, 42);
            _ = next.Observe();
            return await next.InvokeAsync(seed, mode == "clear" ? null : Label("final"));
        }

        static async IAsyncEnumerable<int> Wrap(IAsyncEnumerable<int> source,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var item in source.WithCancellation(ct))
                yield return item;
        }
    }
}
