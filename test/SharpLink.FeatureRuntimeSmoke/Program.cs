using System;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Abstractions.Versioning;
using SharpLink.Benchmarks;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.FeatureRuntimeSmoke;

[RpcService]
public sealed class AddService : IRpcAllocationBaseline
{
    private int _calls;
    internal int Calls => Volatile.Read(ref _calls);

    public ValueTask<int> AddAsync(int left, int right)
    {
        Interlocked.Increment(ref _calls);
        return new(left + right);
    }
}

// Standalone eligibility smoke: one process, one loopback TCP session, c1.
// No transport-owner visibility, resource budget, timing or allocation claim.
internal static class Program
{
    private const int Calls = 4;

    public static async Task Main(string[] args)
    {
#if DEBUG
        await Task.FromException(new InvalidOperationException("Build the feature host in Release."));
#else
#if NET10_0
        const int major = 10;
#elif NET11_0
        const int major = 11;
#else
#error Unsupported feature host target.
#endif
#if SHARPLINK_FEATURE_NATIVE
        const string kind = "nativeaot";
        var binary = Environment.ProcessPath ?? throw new InvalidOperationException("Missing executable.");
#else
        const string kind = "jit";
        var binary = typeof(Program).Assembly.Location;
#endif
        var tfm = $"net{major}.0";
        if (args is not [var target, var engine, "off" or "on", var expectedHash, var path] ||
            target != tfm || engine != kind || Environment.Version.Major != major ||
            RuntimeFeature.IsDynamicCodeCompiled != (kind == "jit") ||
            RuntimeFeature.IsDynamicCodeSupported != (kind == "jit"))
            throw new ArgumentException("Expected net10.0|net11.0 jit|nativeaot off|on <entry-sha256> <new-report> matching the running host.");
        string hash;
        using (var input = File.OpenRead(binary))
            hash = Convert.ToHexStringLower(SHA256.HashData(input));
        if (!string.Equals(expectedHash, hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Loaded entry binary does not match the expected digest.");

        var contract = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
            .Single(m => ReferenceEquals(m.OwnerAssembly, typeof(IRpcAllocationBaseline).Assembly))
            .Contracts.Single(c => c.ContractType == typeof(IRpcAllocationBaseline));
        var method = contract.Methods.Single(m => m.Name == nameof(IRpcAllocationBaseline.AddAsync));
        var enabled = args[2] == "on";
        var result = await ExerciseAsync(contract.ContractId, method.MethodId, enabled)
            .WaitAsync(TimeSpan.FromSeconds(40));
        var report = new Receipt(1, "smoke-only", "tcp-loopback-same-process", 1, Environment.ProcessId,
            tfm, kind, Environment.Version.ToString(), RuntimeInformation.RuntimeIdentifier,
            RuntimeInformation.ProcessArchitecture.ToString(), Path.GetFileName(binary), hash,
            "SharpLink.Benchmarks.IRpcAllocationBaseline.AddAsync(int,int):ValueTask<int>;NonCancellable",
            contract.ContractId, method.MethodId, args[2], result, "not-measured", "not-measured");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, report, SmokeJson.Default.Receipt);
#endif
    }

    private static async Task<Observation> ExerciseAsync(long contractId, long methodId, bool enabled)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = budget.Token;
        var service = new AddService();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .ReplaceService<IRpcAllocationBaseline>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = SharpLinkClientBuilder.Create().UseTcp(IPAddress.Loopback.ToString(), port)
            .DisableRequestTimeout().Build();
        await server.StartAsync(token);
        await client.ConnectAsync(token);
        var proxy = client.CreateProxy<IRpcAllocationBaseline>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(10), token);
        var session = CurrentSession();
        var rpc = proxy.Service;
        if (await rpc.AddAsync(0, 1) != 1 || service.Calls != 1 || CurrentSession() != session)
            throw new InvalidOperationException("Warm-up failed or changed the prepared connection.");

        using var listener = new MeterListener();
        Instrument? duration = null;
        int clientEvents = 0, serverEvents = 0, invalid = 0;
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (!ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter))
                return;
            if (instrument.Enabled)
                Interlocked.Increment(ref invalid);
            if (instrument.Name != "sharplink.calls.duration")
                return;
            if (Interlocked.CompareExchange(ref duration, instrument, null) is not null)
                Interlocked.Increment(ref invalid);
            if (enabled)
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            string? side = null, status = null;
            object? contract = null, method = null;
            foreach (var tag in tags)
            {
                switch (tag.Key)
                {
                    case "rpc.side": side = tag.Value as string; break;
                    case "rpc.sharplink.status": status = tag.Value as string; break;
                    case "rpc.sharplink.contract_id": contract = tag.Value; break;
                    case "rpc.sharplink.method_id": method = tag.Value; break;
                }
            }
            if (!double.IsFinite(value) || value < 0 || status != "Ok" ||
                contract is not long c || c != contractId || method is not long m || m != methodId)
                Interlocked.Increment(ref invalid);
            else if (side == "client")
                Interlocked.Increment(ref clientEvents);
            else if (side == "server")
                Interlocked.Increment(ref serverEvents);
            else
                Interlocked.Increment(ref invalid);
        });
        listener.Start();
        if (duration?.Enabled != enabled || invalid != 0 || SharpLinkTelemetry.ClientActivitySource.HasListeners() ||
            SharpLinkTelemetry.ServerActivitySource.HasListeners())
            throw new InvalidOperationException("Expected an exclusive Meter mode with no tracing.");
        for (int i = 1; i <= Calls; ++i)
        {
            if (await rpc.AddAsync(0, i + 1) != i + 1)
                throw new InvalidOperationException("Unexpected generated Add result.");
        }
        Check(Calls);
        if (await rpc.AddAsync(0, 99) != 99)
            throw new InvalidOperationException("Prepared proxy reuse failed.");
        Check(Calls + 1);
        await client.StopAsync(token);
        await server.StopAsync(TimeSpan.FromSeconds(5), token);
        await client.WaitForShutdownAsync(token);
        await server.WaitForShutdownAsync(token);
        if (client.LifecycleState != SharpLinkClientLifecycleState.Stopped ||
            server.LifecycleState != SharpLinkServerLifecycleState.Stopped ||
            service.Calls != Calls + 2 || invalid != 0 || clientEvents != (enabled ? Calls + 1 : 0) ||
            serverEvents != (enabled ? Calls + 1 : 0))
            throw new InvalidOperationException("Unexpected terminal state or event count.");
        return new(session.ServerInstanceId, session.ServerRegistryEpoch, session.PhysicalSessionId,
            1, Calls, 1, service.Calls, clientEvents, serverEvents, true, true);

        SharpLinkVersionSession CurrentSession()
        {
            var identity = client.GetVersionConnections().Single().ObservedSession;
            if (identity is not { } key || key.PhysicalSessionId == Guid.Empty ||
                key.ServerRegistryEpoch == Guid.Empty || key.ServerInstanceId == Guid.Empty)
                throw new InvalidOperationException("Missing prepared physical session identity.");
            return key;
        }

        void Check(int completed)
        {
            var expected = enabled ? completed : 0;
            if (CurrentSession() != session || service.Calls != completed + 1 ||
                duration.Enabled != enabled || invalid != 0 || clientEvents != expected || serverEvents != expected)
                throw new InvalidOperationException("Unexpected session, handler or Meter receipts.");
        }
    }
}

internal sealed record Observation(Guid ServerInstanceId, Guid ServerRegistryEpoch, Guid PhysicalSessionId,
    int Warmup, int Calls, int Reuse, int TotalHandlerCalls, int ClientDurationEventsIncludingReuse,
    int ServerDurationEventsIncludingReuse, bool SameSessionReused, bool NormalShutdown);

internal sealed record Receipt(int SchemaVersion, string Qualification, string Transport, int Concurrency, int Pid,
    string Tfm, string RuntimeKind, string RuntimePatch, string Rid, string Architecture, string EntryFile,
    string EntrySha256, string ContractShape, long ContractId, long MethodId, string Meter, Observation Witness,
    string OwnerDrain, string EndpointCpu);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(Receipt))]
internal partial class SmokeJson : JsonSerializerContext { }
