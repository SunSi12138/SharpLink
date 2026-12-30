using System.Globalization;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

public enum PortableRank : short { Normal = 1, Priority = 2 }

[SharpPackable]
public sealed partial class PortableParcel
{
    public string Name { get; set; } = "";
    public byte[] Data { get; set; } = [];
    public int[] Numbers { get; set; } = [];
    public Dictionary<string, string> Tags { get; set; } = [];
    public PortableRank Rank { get; set; }
    public int? Limit { get; set; }
}

[RpcContract, SharpLinkDiscoverable]
public interface IPortableWireProbe : IService
{
    [NonCancellable]
    ValueTask<PortableParcel> UpdateAsync(PortableParcel parcel, int delta);

    [NonCancellable]
    ValueTask<PortableTimestamp> TimestampAsync(PortableTimestamp value);

    [NonCancellable]
    ValueTask<PortableUuid> UuidAsync(PortableUuid value);
}

public sealed class PortableWireProfileTests
{
    private sealed class Probe : IPortableWireProbe
    {
        public ValueTask<PortableTimestamp> TimestampAsync(PortableTimestamp value) => ValueTask.FromResult(value);
        public ValueTask<PortableUuid> UuidAsync(PortableUuid value) => ValueTask.FromResult(value);

        public ValueTask<PortableParcel> UpdateAsync(PortableParcel parcel, int delta)
        {
            parcel.Limit += delta;
            return ValueTask.FromResult(parcel);
        }
    }

    private static SharpLinkServerBuilder Listener() =>
        SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .DisableAutomaticServiceRegistration()
            .ReplaceService<IPortableWireProbe>(new Probe())
            .ReplaceService<IJsonGateway>(new JsonGateway());

    [Test]
    public async Task StrictProfileAcceptsGeneratedPortableCodecsWithoutEnablingDiscovery()
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timer.Token;
        var document = SharpLinkGeneratedSchemas.Get<IPortableWireProbe>().ToArray();
        var schema = SharpLinkSchemaCodec.Decode(document);
        SharpLinkPortableWireProfile.Validate(schema);
        var kinds = schema.Types.Select(t => t.Kind).ToHashSet();
        if (!kinds.IsSupersetOf([SchemaTypeKind.String, SchemaTypeKind.Bytes, SchemaTypeKind.Array,
                SchemaTypeKind.Map, SchemaTypeKind.Struct, SchemaTypeKind.Enum, SchemaTypeKind.Nullable,
                SchemaTypeKind.Uuid, SchemaTypeKind.Timestamp]))
            throw new InvalidOperationException("The generated contract did not use portable SharpPack layouts.");

        var builder = Listener();
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().UseProtocol(o => o.RequirePortableWireProfile = true)
            .RequireContract<IPortableWireProbe>().Build();
        await client.ConnectAsync(ct);
        var probe = client.GetProxy<IPortableWireProbe>();
        var timestamp = new PortableTimestamp(DateTime.UnixEpoch.AddTicks(1));
        var uuid = new PortableUuid(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        if (await probe.TimestampAsync(timestamp).AsTask().WaitAsync(ct) != timestamp ||
            await probe.UuidAsync(uuid).AsTask().WaitAsync(ct) != uuid)
            throw new InvalidOperationException("The portable scalar values changed in transit.");
        var result = await probe.UpdateAsync(new PortableParcel
        {
            Name = "A中🍎",
            Data = [0, 255, 16],
            Numbers = [11, -12],
            Tags = new() { ["a"] = "茶" },
            Rank = PortableRank.Priority,
            Limit = 7
        }, 35).AsTask().WaitAsync(ct);
        if (result.Name != "A中🍎" || result.Limit != 42 || result.Tags["a"] != "茶" ||
            result.Rank != PortableRank.Priority || result.Numbers is not [11, -12] || result.Data is not [0, 255, 16])
            throw new InvalidOperationException("The returned parcel changed shape.");

        if (Environment.GetEnvironmentVariable("SHARPLINK_PORTABLE_PYTHON") is { Length: > 0 } interpreter)
            await ProbePythonAsync(interpreter, port, document, ct);
    }

    [Test]
    [Arguments(256)]
    [Arguments(0)]
    public async Task MixedContractCannotAcquireHandshakeOrOverflowGrants(int maximum)
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var builder = Listener();
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(timer.Token);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().UseProtocol(options =>
            {
                options.RequirePortableWireProfile = true;
                options.MaxHandshakeBindEntries = maximum;
            }).RequireContract<IJsonGateway>().Build();
        try { await client.ConnectAsync(timer.Token); }
        catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.FailedPrecondition) { return; }
        throw new InvalidOperationException("A mixed contract must fail before readiness.");
    }

    private static async Task ProbePythonAsync(string interpreter, int port, byte[] schema, CancellationToken ct)
    {
        var path = Path.Combine("test", "SharpLink.UnitTests", "Protocol", "Vectors", "portable_v3.py");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path)))
            directory = directory.Parent;
        if (directory is null)
            throw new FileNotFoundException("Run from a SharpLink source checkout.", path);
        var owner = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
            .Single(m => m.OwnerAssembly == typeof(IPortableWireProbe).Assembly);
        var mixed = owner.Contracts.Single(c => c.ContractType == typeof(IJsonGateway));
        var start = new ProcessStartInfo(interpreter)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                Path.Combine(directory.FullName, path), port.ToString(CultureInfo.InvariantCulture),
                owner.RpcAssemblyHash.High.ToString(CultureInfo.InvariantCulture),
                owner.RpcAssemblyHash.Low.ToString(CultureInfo.InvariantCulture),
                mixed.ContractId.ToString(CultureInfo.InvariantCulture)
            }
        };
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start Python.");
        try
        {
            var errors = child.StandardError.ReadToEndAsync(ct);
            await child.StandardInput.BaseStream.WriteAsync(schema, ct);
            child.StandardInput.Close();
            await child.WaitForExitAsync(ct);
            var diagnostics = await errors;
            if (child.ExitCode != 0)
                throw new InvalidOperationException($"Python wire probe failed ({child.ExitCode}): {diagnostics}");
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }
}
