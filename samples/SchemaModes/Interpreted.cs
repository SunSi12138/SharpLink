using System.Text.Json;
using System.Text.Json.Nodes;
using SchemaModes;
using SharpLink.DynamicClient;

await using var node = Connection.Client(int.Parse(args[0])).UseGeneratedManifests([]).Build();
await node.StartAsync();
await using var client = await node.OpenSessionAsync("store");
var view = await Discovery.OpenAsync(client, args[1]);
var mode = args[2];
foreach (var x in Input.Cases)
{
    var tiny = await InvokeAsync("TinyAsync", new { x.A, x.B, x.Timestamp });
    x.CheckTiny(tiny["A"]!.GetValue<int>(), tiny["B"]!.GetValue<int>(), tiny["Timestamp"]!.GetValue<long>());

    var order = await InvokeAsync("OrderAsync", new
    {
        x.Id, x.Customer, x.Total, ShipTo = new { x.City, x.Zone }, x.Items
    });
    var address = order["ShipTo"]!;
    x.CheckOrder(order["Id"]!.GetValue<long>(), order["Customer"]!.GetValue<string>(), order["Total"]!.GetValue<double>(),
        address["City"]!.GetValue<string>(), address["Zone"]!.GetValue<int>(),
        order["Items"]!.AsArray().Select(item => item!.GetValue<string>()));

    var bulk = await InvokeAsync("BulkAsync", new { x.Seq, Info = new { x.Tag, x.Revision }, x.Payload });
    var info = bulk["Info"]!;
    x.CheckBulk(bulk["Seq"]!.GetValue<long>(), info["Tag"]!.GetValue<string>(), info["Revision"]!.GetValue<int>(),
        Convert.FromBase64String(bulk["Payload"]!.GetValue<string>()));
}
Console.WriteLine($"Mode {mode} passed with owner {args[1]}.");

async Task<JsonNode> InvokeAsync(string method, object value)
{
    var request = new { value };
    var response = mode switch
    {
        "2a" => await view.InvokeNodeAsync(method, JsonSerializer.SerializeToNode(request)),
        "2b" => JsonNode.Parse(await view.InvokeAsync(method, JsonSerializer.SerializeToUtf8Bytes(request))),
        _ => throw new ArgumentException("Choose 2a or 2b.")
    };
    return response ?? throw new InvalidDataException($"No response from {method}.");
}
