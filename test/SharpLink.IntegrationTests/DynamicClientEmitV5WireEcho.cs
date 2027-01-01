namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    public async Task EmitV5AndInterpreterExchangeWireVectorsWithStaticProcess()
    {
        var native = Environment.GetEnvironmentVariable("SHARPLINK_V5_NATIVE_LAYOUT_ECHO");
        var start = new ProcessStartInfo(native ?? "dotnet");
        if (native == null)
            start.ArgumentList.Add(Path.Combine(BuildPaths.Output("SharpLink.AotSmoke"), "SharpLink.AotSmoke.dll"));

        await CodecVectorExchange.RunAsync(CachedSchema(SchemaManifest()), start, CodecVectorChecks.EnvironmentTag);
    }
}
