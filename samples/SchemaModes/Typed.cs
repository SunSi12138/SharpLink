using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;

namespace SchemaModes;

internal static class Typed
{
    internal static string Fingerprint => SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
        .Single(x => x.OwnerAssembly == typeof(IStore).Assembly).RpcAssemblyHash.ToString();

    // Compiled twice. The second project contains only the CLI-generated contract.
    internal static async Task CallAsync(int port)
    {
        await using var client = Connection.Client(port).Build();
        await client.StartAsync();
        await using var session = await client.OpenSessionAsync("store");
        var service = session.GetProxy<IStore>();
        var values = service.CombineAsync(Numbers(19, 23), Numbers(17, 25), CancellationToken.None);
        var combined = new List<int>();
        await foreach (var item in values) combined.Add(item);
        if (!combined.SequenceEqual(new[] { 19, 23, 17, 25 }))
            throw new InvalidDataException("Incorrect named stream values.");

        static async IAsyncEnumerable<int> Numbers(int first, int second)
        {
            await Task.Yield();
            yield return first;
            yield return second;
        }

        foreach (var x in Input.Cases)
        {
            var tiny = await service.TinyAsync(new TinyDto { A = x.A, B = x.B, Timestamp = x.Timestamp });
            x.CheckTiny(tiny.A, tiny.B, tiny.Timestamp);

            var order = await service.OrderAsync(new OrderDto
            {
                Id = x.Id, Customer = x.Customer, Total = x.Total,
                ShipTo = new Address { City = x.City, Zone = x.Zone }, Items = [.. x.Items]
            });
            x.CheckOrder(order.Id, order.Customer, order.Total, order.ShipTo.City, order.ShipTo.Zone, order.Items);

            var bulk = await service.BulkAsync(new BulkDto
            {
                Seq = x.Seq, Info = new ReceiptInfo { Tag = x.Tag, Revision = x.Revision }, Payload = x.Payload
            });
            x.CheckBulk(bulk.Seq, bulk.Info.Tag, bulk.Info.Revision, bulk.Payload);
        }
    }
}
