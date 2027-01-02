using SharpLink.Abstractions.Generated;
using SharpLink.Client;
using SharpLink.ReferenceRooting.PackageClient;
using SharpLink.ReferenceRooting.PackageContracts;
using SharpLink.Server;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
var pipe = "sl-projection-" + Guid.NewGuid().ToString("N");
await using var server = SharpLinkServerBuilder.Create().UseNamedPipe(pipe).Build();
await server.StartAsync(token);
await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseNamedPipe(pipe).Build();
await client.ConnectAsync(token);
await ProjectionProbe.RunAsync(client, token);

var manifest = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
    .Single(m => m.OwnerAssembly == typeof(IReferencedPackageService).Assembly);
var contract = manifest.Contracts.Single();
Console.WriteLine(FormattableString.Invariant($"net{Environment.Version.Major}.{Environment.Version.Minor} {contract.ContractId}"));
foreach (var method in contract.Methods.OrderBy(m => m.MethodId))
    Console.WriteLine(FormattableString.Invariant($"{method.Name} {method.MethodId} {method.SignatureHash}"));
