using System;
using System.Linq;
using System.Threading.Tasks;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public Task ManagedImmutableArrayDecoderShouldTransferItsFreshArrayOnlyAfterValidation()
    {
        var source = BuildSource("""
[SharpLink.Sdk.RpcSerializable]
public sealed class ManagedArrayEnvelope
{
    public System.Collections.Immutable.ImmutableArray<ManagedArrayItem> Items { get; set; }
}

[SharpLink.Sdk.RpcSerializable]
public sealed class ManagedArrayItem
{
    public string Text { get; set; }
}
""");

        var decoder = RunGeneratorAndGetSources(source)
            .Single(static text => text.Contains("ImmutableCollectionsMarshal.AsImmutableArray(items)", StringComparison.Ordinal));

        const string transfer = "return global::System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(items);";
        var position = decoder.IndexOf(transfer, StringComparison.Ordinal);
        Ensure(position >= 0, "the generated managed array decoder must transfer its fresh array");
        Ensure(decoder[..position].TrimEnd().EndsWith("RpcGeneratedCodecWire.EnsureFullyConsumed(reader);", StringComparison.Ordinal),
            "the fresh array must only be transferred after validation");
        Ensure(!decoder.Contains("ImmutableArray.CreateRange(items)", StringComparison.Ordinal),
            "the generated managed decoder must not copy the fresh array into a second array");
        return Task.CompletedTask;
    }
}
