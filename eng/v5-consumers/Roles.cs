using System.Diagnostics;
using System.Globalization;
using System.Net;
using SharpLink;
using SharpLink.Sdk;

// Built as three distinct applications. Only the bidirectional image has both paths.
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var ct = timeout.Token;
#if !OUTBOUND
if (args.Length == 0)
{
    var builder = SharpLinkNode.CreateBuilder().ListenTcp("in", IPAddress.Loopback, 0).AllowAnonymous("in");
    var echo = new Echo();
#if BIDIRECTIONAL
    var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
    builder.OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; });
    echo.Callback = accepted.Task;
#endif
    await using var listener = builder.Build();
    await using var service = await listener.CreateServiceAsync<IEcho>(echo, Expose.On("in"), ct);
    await listener.StartAsync(ct);
    Console.WriteLine(((IPEndPoint)listener.GetLocalEndPoint("in")!).Port);
    if (await Console.In.ReadLineAsync(ct) != "done" || echo.Calls != 1)
        throw new InvalidOperationException("The listener did not receive exactly one call.");
    Console.WriteLine(Environment.WorkingSet);
    return;
}
#endif
#if !INBOUND
await using var dialer = SharpLinkNode.CreateBuilder()
    .DialTcp("out", "127.0.0.1", int.Parse(args.Single(), CultureInfo.InvariantCulture))
#if OUTBOUND
    .OutboundOnly("out")
#endif
    .AllowAnonymous("out").Build();
#if BIDIRECTIONAL
var reverse = new Echo();
await using var callback = await dialer.CreateServiceAsync<IEcho>(reverse, Expose.On("out"), ct);
const int request = 40;
#else
const int request = 41;
#endif
await dialer.StartAsync(ct);
await using var session = await dialer.OpenSessionAsync("out", ct);
var start = Stopwatch.GetTimestamp();
int result = await session.GetProxy<IEcho>().EchoAsync(request, ct);
var elapsed = Stopwatch.GetElapsedTime(start);
if (result != 42) throw new InvalidOperationException("Incorrect response.");
#if BIDIRECTIONAL
if (reverse.Calls != 1) throw new InvalidOperationException("Expected exactly one reverse call.");
#endif
Console.WriteLine(FormattableString.Invariant($"{elapsed.TotalMicroseconds:R} {Environment.WorkingSet}"));
#endif

[RpcContract]
public interface IEcho : IService
{
    ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken);
}

#if !OUTBOUND
[RpcService]
public sealed class Echo : IEcho
{
    public int Calls;
#if BIDIRECTIONAL
    public Task<PeerSession>? Callback { get; set; }
    public async ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        if (Callback is null) return value + 1;
        var peer = await Callback.WaitAsync(cancellationToken);
        return await peer.GetProxy<IEcho>().EchoAsync(value + 1, cancellationToken);
    }
#else
    public ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        return ValueTask.FromResult(value + 1);
    }
#endif
}
#endif
