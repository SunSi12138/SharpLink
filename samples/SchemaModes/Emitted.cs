using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using SchemaModes;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

await using var client = Connection.Client(int.Parse(args[0])).BuildSchemaOnlyClient();
var view = await Discovery.OpenAsync(client, args[1]);
var schema = view.Schema;

try
{
    using var all = new SharpLinkEmitClient(view);
    throw new InvalidDataException("Full compilation should reject the map and nullable field.");
}
catch (NotSupportedException) { }

using var emit = SharpLinkEmitClient.ForMethods(view, "TinyAsync", "OrderAsync", "BulkAsync");
var tinyType = ArgumentType("TinyAsync");
var orderType = ArgumentType("OrderAsync");
var addressType = schema.Types[orderType].Fields!.Single(f => f.Name == "ShipTo").TypeIndex;
var bulkType = ArgumentType("BulkAsync");
var infoType = schema.Types[bulkType].Fields!.Single(f => f.Name == "Info").TypeIndex;

foreach (var x in Input.Cases)
{
    var tiny = await CallAsync("TinyAsync", emit.Create(tinyType, x.A, x.B, x.Timestamp));
    x.CheckTiny((int)tiny[0]!, (int)tiny[1]!, (long)tiny[2]!);

    var shipTo = emit.Create(addressType, x.City, x.Zone);
    var order = await CallAsync("OrderAsync", emit.Create(orderType, x.Id, x.Customer, x.Total, shipTo, x.Items));
    var address = (ITuple)order[3]!;
    x.CheckOrder((long)order[0]!, (string)order[1]!, (double)order[2]!,
        (string)address[0]!, (int)address[1]!, (string[])order[4]!);

    var metadata = emit.Create(infoType, x.Tag, x.Revision);
    var bulk = await CallAsync("BulkAsync", emit.Create(bulkType, x.Seq, metadata, x.Payload));
    var info = (ITuple)bulk[1]!;
    x.CheckBulk((long)bulk[0]!, (string)info[0]!, (int)info[1]!, (byte[])bulk[2]!);
}

// The server verifies exactly one Product call, from the explicit interpreter path.
try
{
    await emit.InvokeAsync("ProductAsync");
    throw new InvalidDataException("An unselected method was dispatched.");
}
catch (NotSupportedException) { }
var product = JsonNode.Parse(await view.InvokeAsync("ProductAsync"));
if (!JsonNode.DeepEquals(product, JsonNode.Parse("""{"Stock":null,"Labels":{"tea":"茶"}}""")))
    throw new InvalidDataException("Unexpected interpreter fallback result.");
Console.WriteLine($"Mode 3 and explicit interpreter fallback passed with owner {args[1]}.");

int ArgumentType(string method)
{
    var request = schema.Methods.Single(m => m.Name == method).RequestTypeIndex;
    return schema.Types[request].Fields!.Single().TypeIndex;
}

async Task<ITuple> CallAsync(string method, ITuple value)
{
    var request = schema.Methods.Single(m => m.Name == method).RequestTypeIndex;
    return (ITuple)(await emit.InvokeAsync(method, emit.Create(request, value)))!;
}
