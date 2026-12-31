using System.Runtime.CompilerServices;
using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using SharpLink.Schema;
using SchemaModes;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

await using var node = Connection.Client(int.Parse(args[0])).UseGeneratedManifests([]).Build();
await node.StartAsync();
await using var client = await node.OpenSessionAsync("store");
var view = await Discovery.OpenAsync(client, args[1]);
var schema = view.Schema;

using var emit = new SharpLinkEmitClient(view);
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

// Verify the same response against both codecs without issuing a second RPC.
var product = emit.BindMethod("ProductAsync");
var result = (ITuple)(await product.InvokeAsync())!;
if (result[0] is not null || result[1] is not Dictionary<string, string> labels ||
    labels.Count != 1 || labels["tea"] != "茶")
    throw new InvalidDataException("Unexpected emitted product.");
var wire = new ArrayBufferWriter<byte>();
emit.GetCodec(product.Schema.ResponseTypeIndex).Serialize(result, wire);
var json = new ArrayBufferWriter<byte>();
using (var writer = new Utf8JsonWriter(json))
    StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(
        wire.WrittenSpan, schema, product.Schema.ResponseTypeIndex, writer);
if (!JsonNode.DeepEquals(JsonNode.Parse(json.WrittenSpan), JsonNode.Parse("""{"Stock":null,"Labels":{"tea":"茶"}}""")))
    throw new InvalidDataException("Product fields differ between codecs.");
Console.WriteLine($"Mode 3 passed with owner {args[1]}.");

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
