using System.Net;
using QuicSample;
using SharpLink;
using SharpLink.Sdk;
using SharpLink.Transport.Quic;

if (!QuicNodeExtensions.IsSupported)
{
    Console.Error.WriteLine("This host requires MsQuic and TLS 1.3 support.");
    return 2;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
using var certificates = new LocalCertificates();
await using var listener = SharpLinkNode.CreateBuilder()
    .ListenQuic("quotes", new IPEndPoint(IPAddress.Loopback, 0), certificates.Server)
    .AllowAnonymous("quotes").Build();
await using var service = await listener.CreateServiceAsync<IPrice>(new Price(), Expose.On("quotes"), token);
await listener.StartAsync(token);

var address = (IPEndPoint)listener.GetLocalEndPoint("quotes")!;
await using var dialer = SharpLinkNode.CreateBuilder()
    .DialQuic("service", address, "localhost", new() { PrivateRoot = certificates.Root })
    .AllowAnonymous("service").Build();
await dialer.StartAsync(token);
await using var second = await dialer.OpenSessionAsync("service", token);
await using (var first = await dialer.OpenSessionAsync("service", token))
{
    Console.WriteLine(await first.GetProxy<IPrice>().TotalAsync(6, 7, token));
}
Console.WriteLine(await second.GetProxy<IPrice>().TotalAsync(3, 7, token));
return 0;

[RpcContract]
public interface IPrice : IService
{
    ValueTask<int> TotalAsync(int units, int cents, CancellationToken cancellationToken);
}

[RpcService]
public sealed class Price : IPrice
{
    public ValueTask<int> TotalAsync(int units, int cents, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(checked(units * cents));
    }
}
