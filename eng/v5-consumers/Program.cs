using System.Net;
using SharpLink;
using SharpLink.Abstractions;
using SharpLink.Sdk;
#if HOSTED
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharpLink.Hosting;
#elif QUIC
using SharpLink.Transport.Quic;
using SharpLink.Transport.Quic.Tests;
#elif GATEWAY
using System.Text.Json;
using SharpLink.Interop.JsonRpc;
#elif DYNAMIC || EMIT
using SharpLink.DynamicClient;
#if EMIT
using SharpLink.DynamicClient.Emit;
#endif
#endif

if (SharpLinkGeneratedSchemas.Get<IEcho>().IsEmpty)
    throw new InvalidOperationException("The generated schema is missing.");

#if !CONTRACTS
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
#if HOSTED
var services = new ServiceCollection();
services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
var pipe = "sharplink-health-" + Guid.NewGuid().ToString("N");
var probeCalls = 0;
var allowProbe = true;
var healthIdentity = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
    SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("monitor",
        scopes: Volatile.Read(ref allowProbe) ? ["probe"] : []))));
services.AddSharpLinkNode("local", builder => builder.ListenTcp("in", IPAddress.Loopback, 0)
        .ListenPipe("monitor", pipe).Authenticate("monitor", healthIdentity)
        .DialPipe("out", pipe).AllowAnonymous("in", "out"))
    .AddSharpLinkService<IEcho, Echo>("local", Expose.On("in", "monitor").AllowHealthProbes("probe"))
    .AddSharpLinkReadinessCheck("local", "echo-ready", [("in", typeof(IEcho))])
    .AddSharpLinkProbeHealthCheck<IEcho>("local", "echo-probe", "loop", TimeSpan.FromSeconds(3), async (proxy, ct) =>
    {
        Interlocked.Increment(ref probeCalls);
        return await proxy.EchoAsync(23, ct) == 23;
    });
await using var provider = services.BuildServiceProvider();
var accessor = provider.GetRequiredService<ISharpLinkNodeAccessor>();
var hosted = provider.GetServices<IHostedService>().ToArray();
if (accessor.TryGetNode("local", out _)) throw new InvalidOperationException("Node visible before startup.");
foreach (var service in hosted) await service.StartAsync(token);
var listener = accessor.GetNode("local");
var health = provider.GetRequiredService<HealthCheckService>();
var before = await health.CheckHealthAsync(token);
if (before.Entries["echo-ready"].Status != HealthStatus.Healthy ||
    !Equals(before.Entries["echo-probe"].Data["stage"], "target") || probeCalls != 0)
    throw new InvalidOperationException("The probe bypassed the missing target.");
var created = await listener.TryCreateTargetAsync("loop", new(["out"]) { RequiredContracts = [typeof(IEcho)] }, token);
if (!created.Succeeded || created.Value is not { } target) throw new InvalidOperationException("No hosted target.");
await target.WaitForReadyAsync(TimeSpan.FromSeconds(10), token);
if ((await health.CheckHealthAsync(token)).Status != HealthStatus.Healthy || probeCalls != 1)
    throw new InvalidOperationException("The packaged probe failed.");
var initial = new RpcChangeRevision(listener.PublisherEpoch, target.RegistrationId, target.Revision);
var conflict = await target.TryReplaceAsync(new([]), TimeSpan.FromSeconds(3), target.Revision + 1, token);
if (conflict.Code != RpcChangeCode.Conflict || target.RevisionStamp != initial || !target.Status.IsReady)
    throw new InvalidOperationException("Stale replacement changed the target.");
foreach (var foreign in new[]
{
    initial with { PublisherEpoch = Guid.NewGuid() },
    initial with { RegistrationId = Guid.NewGuid() },
})
{
    var rejected = await target.TryRefreshAsync(
        _ => throw new InvalidOperationException("Foreign refresh ran the resolver."),
        TimeSpan.FromSeconds(3), expectedChange: foreign, cancellationToken: token);
    if (rejected.Code != RpcChangeCode.Conflict || rejected.Value != null ||
        target.RevisionStamp != initial || !target.Status.IsReady)
        throw new InvalidOperationException("A foreign condition changed the target.");
}
var refresh = await target.TryRefreshAsync(_ => ValueTask.FromResult(new NodeTargetResolution(1, new([]))),
    TimeSpan.FromSeconds(3), expectedChange: initial, cancellationToken: token);
if (refresh.Value is not { } published || published.RevisionStamp != target.RevisionStamp ||
    published.Revision != initial.Revision + 1 || target.Status.IsReady)
    throw new InvalidOperationException("Empty resolution did not retire the old pool.");
await published.Retirement.WaitAsync(token);
var withdrawn = await health.CheckHealthAsync(token);
if (withdrawn.Entries["echo-ready"].Status != HealthStatus.Healthy ||
    !Equals(withdrawn.Entries["echo-probe"].Data["stage"], "target") || probeCalls != 1)
    throw new InvalidOperationException("A retired pool was still probed.");

// A fresh session can be ready for ordinary calls without permission to run probes.
Volatile.Write(ref allowProbe, false);
long? expectedRevision = published.Revision;
var restored = await target.TryReplaceAsync(new(["out"]) { RequiredContracts = [typeof(IEcho)] },
    TimeSpan.FromSeconds(10), expectedRevision: expectedRevision, cancellationToken: token);
if (restored.Value is not { } replacement || replacement.RevisionStamp != target.RevisionStamp)
    throw new InvalidOperationException("Target pool was not restored.");
await target.WaitForReadyAsync(TimeSpan.FromSeconds(10), token);
var stale = await target.TryRemoveAsync(published.RevisionStamp, token);
if (stale.Code != RpcChangeCode.Conflict || stale.Value != null || target.RevisionStamp != replacement.RevisionStamp)
    throw new InvalidOperationException("A stale receipt withdrew the replacement.");
var denied = await health.CheckHealthAsync(token);
if (denied.Entries["echo-ready"].Status != HealthStatus.Healthy ||
    !Equals(denied.Entries["echo-probe"].Data["stage"], "probe") || probeCalls != 2 ||
    await target.GetProxy<IEcho>().EchoAsync(29, token) != 29)
    throw new InvalidOperationException("The probe permission changed ordinary call readiness.");
var removed = await target.TryRemoveAsync(expectedChange: replacement.RevisionStamp, cancellationToken: token);
if (removed.Value is not { } receipt || receipt.RegistrationId != target.RegistrationId ||
    receipt.RevisionStamp != target.RevisionStamp)
    throw new InvalidOperationException("Hosted target returned an invalid withdrawal receipt.");
// A positional default must still bind to the nullable numeric overload.
if ((await target.TryRemoveAsync(default, token)).Value != receipt)
    throw new InvalidOperationException("Repeated withdrawal lost its receipt.");
await receipt.Retirement.WaitAsync(token);
#else
#if QUIC
if (!QuicNodeExtensions.IsSupported)
    throw new PlatformNotSupportedException("The packaged QUIC test requires native QUIC and TLS 1.3.");
using var certs = new TestCertificates();
var builder = SharpLinkNode.CreateBuilder().ListenQuic("in", new IPEndPoint(IPAddress.Loopback, 0), certs.Server);
#else
var builder = SharpLinkNode.CreateBuilder().ListenTcp("in", IPAddress.Loopback, 0);
#if GATEWAY || DYNAMIC || EMIT
builder.AllowDiscovery("in");
#endif
#endif
await using var listener = builder.AllowAnonymous("in").Build();
await using var local = await listener.CreateServiceAsync<IEcho>(new Echo(), Expose.On("in"), token);
await listener.StartAsync(token);
#endif

var endpoint = (IPEndPoint)listener.GetLocalEndPoint("in")!;
await using var dialer = SharpLinkNode.CreateBuilder()
#if QUIC
    .DialQuic("out", endpoint, "localhost", new() { PrivateRoot = certs.Root })
#else
    .DialTcp("out", "127.0.0.1", endpoint.Port)
#endif
    .AllowAnonymous("out").Build();
await dialer.StartAsync(token);
await using (var session = await dialer.OpenSessionAsync("out", token))
{
    if (await session.GetProxy<IEcho>().EchoAsync(42, token) != 42)
        throw new InvalidOperationException("The generated proxy returned the wrong value.");
#if GATEWAY
    await using var gateway = new JsonRpcBridgeDispatcher();
    await gateway.MountSchemasAsync(session, [typeof(IEcho).FullName!], token);
    var reply = await gateway.HandleMessageAsync(
        """{"jsonrpc":"2.0","id":7,"method":"IEcho.EchoAsync","params":[19]}"""u8.ToArray(), token);
    using var json = JsonDocument.Parse(reply ?? throw new InvalidOperationException("No gateway reply."));
    if (json.RootElement.GetProperty("result").GetInt32() != 19)
        throw new InvalidOperationException("The mounted service returned the wrong value.");
#elif DYNAMIC || EMIT
    var view = await SharpLinkDynamicClient.CreateAsync(session, nameof(IEcho), token);
#if EMIT
    using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
    var echo = plan.BindMethod(nameof(IEcho.EchoAsync));
    if (await echo.InvokeAsync(echo.CreateArguments(19), token) is not 19)
        throw new InvalidOperationException("The emitted proxy returned the wrong value.");
#else
    var echo = view.BindMethod(nameof(IEcho.EchoAsync));
    var reply = await echo.InvokeUtf8Async("""{"value":19}"""u8.ToArray(), token);
    if (!reply.AsSpan().SequenceEqual("19"u8))
        throw new InvalidOperationException("The interpreter returned the wrong value.");
#endif
#endif
}
#if HOSTED
foreach (var service in hosted.Reverse()) await service.StopAsync(token);
if (accessor.TryGetNode("local", out _)) throw new InvalidOperationException("Stopped node still visible.");
var stopped = await health.CheckHealthAsync(token);
if (stopped.Entries.Count != 3 || stopped.Entries.Values.Any(entry =>
        entry.Status != HealthStatus.Unhealthy || !Equals(entry.Data["stage"], "node")) || probeCalls != 2)
    throw new InvalidOperationException("Health checks did not report the stopped node.");
#endif

[RpcService]
public sealed class Echo : IEcho
{
    public ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken)
        => ValueTask.FromResult(value);
}
#endif

[RpcContract, SharpLinkDiscoverable]
public interface IEcho : IService
{
    ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken);
}
