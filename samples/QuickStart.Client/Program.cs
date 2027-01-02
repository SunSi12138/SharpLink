using SharpLink.Abstractions;
using QuickStart.Contracts;
using SharpLink;
using SharpLink.Sdk;

[assembly: SharpLinkRpcContracts(typeof(IGreetingService))]

const int port = 50051;
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await using var client = SharpLinkNode.CreateBuilder()
    .DialTcp("greeting", "127.0.0.1", port)
    .AllowAnonymous("greeting")
    .Build();
await client.StartAsync(timeout.Token);
await using var session = await client.OpenSessionAsync("greeting", timeout.Token);
var greetings = session.GetProxy<IGreetingService>();
var reply = await greetings.GreetAsync(
    new GreetingRequest { Name = "SharpLink" },
    timeout.Token);

if (!string.Equals(reply.Message, "Hello, SharpLink!", StringComparison.Ordinal))
    throw new InvalidOperationException($"Unexpected Quick Start response: '{reply.Message}'.");

Console.WriteLine($"QUICKSTART_CLIENT_PASS response={reply.Message}");
