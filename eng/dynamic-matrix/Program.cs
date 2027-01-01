using System.Runtime.InteropServices;
using System.Text.Json;

internal static partial class Matrix
{
    private static SharpLinkNode Host(string pipe)
    {
        var auth = SharpLinkAuthenticator.CreateServer(static (request, _) =>
            ValueTask.FromResult(request.Payload.Span.SequenceEqual("reader"u8)
                ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader", "north", ["read"]))
                : request.Payload.Span.SequenceEqual("guest"u8)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("guest", "south"))
                    : SharpLinkAuthenticationResult.Reject()));
        return SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).Authenticate("in", auth)
            .AllowDiscovery("in").UseLimits(Store.Limits).Build();
    }

    private static SharpLinkNode Client(string pipe, bool guest = false)
    {
        var auth = SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("store"))));
        var login = SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(
            guest ? "guest"u8.ToArray() : "reader"u8.ToArray()));
        return SharpLinkNode.CreateBuilder().DialPipe("out", pipe).Authenticate("out", auth, login)
            .UseLimits(Store.Limits).Build();
    }

    private static async Task Main(string[] args)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = guard.Token;
        var pipe = args[1];
        object result;
        if (args[0] == "type-host")
            result = await TypeHost(pipe, ct);
        else if (args[0] is "types" or "profile")
        {
            await using var client = Client(pipe);
            await client.StartAsync(ct);
            await using var peer = await client.OpenSessionAsync("out", ct);
            result = args[0] == "types" ? await TypeCorpus(peer, ct)
                : await Profile(peer, args[2], int.Parse(args[3]), int.Parse(args[4]), ct);
        }
        else
        {
            await using var host = Host(pipe);
            var service = new Store();
            await using var handle = await host.CreateServiceAsync<IMatrix>(service, Expose.On("in").RequireScope("read"), ct);
            await host.StartAsync(ct);
            if (args[0] == "matrix")
                result = await Replay(pipe, host, service, handle, ct);
            else if (args[0] == "host")
            {
                Console.WriteLine("ready");
                Check(await Console.In.ReadLineAsync(ct) == "done", "Missing measurements.");
                int calls = int.Parse(args[2]);
                Check(service.Products == calls && service.Rows == calls && service.Joins == calls &&
                    service.JoinExits == calls && service.Sums == calls && service.Posts == calls && service.ValidPosts == calls,
                    $"Wrong invocation counts: {Counts(service)}.");
                result = Counts(service);
            }
            else throw new ArgumentException("Unknown mode");
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            pipe,
            runtime = RuntimeInformation.FrameworkDescription,
            serverGC = System.Runtime.GCSettings.IsServerGC,
            result
        }));
    }

    private static object Counts(Store s) => new { s.Products, s.Rows, s.Posts, s.ValidPosts, s.Sums, s.Joins, s.JoinExits };
}
