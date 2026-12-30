using System.Text;
using SharpLink.Abstractions;
using SharpLink.Client;

namespace SchemaModes;

internal static class Connection
{
    internal static readonly byte[] Token = Encoding.UTF8.GetBytes(
        Environment.GetEnvironmentVariable("SCHEMA_MODES_TOKEN") ?? throw new InvalidOperationException("Missing token."));

    internal static SharpLinkClientBuilder Client(int port) =>
        SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(Token)));
}

// Shared test values only. Schema-driven clients have no IStore or generated DTO references.
internal sealed class Input(int seed)
{
    internal static IEnumerable<Input> Cases => [new(1), new(39)];

    internal int A => -500 * seed;
    internal int B => 17 + seed;
    internal long Timestamp => 9_007_199_254_740_992L + seed;
    internal long Id => 4_000_000_000L + seed;
    internal string Customer => $"茶客-{seed}";
    internal double Total => 5.25 * seed;
    internal string City => $"杭州-{seed}";
    internal int Zone => 310000 + seed;
    internal string[] Items { get; } = Enumerable.Range(1, 10).Select(i => $"茶-{seed}-{i}").ToArray();
    internal long Seq => -8_000_000_000L + seed;
    internal string Tag => $"batch-{seed}";
    internal int Revision => 7 + seed;
    internal byte[] Payload { get; } = Enumerable.Range(0, 4096).Select(i => (byte)((i * 7 + seed) % 256)).ToArray();

    internal void CheckTiny(int a, int b, long timestamp)
    {
        if (a != A || b != B || timestamp != Timestamp + 1)
            throw new InvalidDataException("Tiny response differs.");
    }

    internal void CheckOrder(long id, string customer, double total, string city, int zone, IEnumerable<string> items)
    {
        if (id != Id || customer != Customer || total != Total || city != City + "!" ||
            zone != Zone || !items.SequenceEqual(Items.Reverse()))
            throw new InvalidDataException("Order response differs.");
    }

    internal void CheckBulk(long seq, string tag, int revision, byte[] payload)
    {
        if (seq != Seq || tag != Tag || revision != Revision + 1 || !payload.SequenceEqual(Payload.Reverse()))
            throw new InvalidDataException("Bulk response differs.");
    }
}
