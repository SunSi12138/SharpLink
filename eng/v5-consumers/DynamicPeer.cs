using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpLink;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.DynamicClient;
using SharpLink.Schema;
#if EMITTED
using SharpLink.DynamicClient.Emit;
#endif

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var ct = timeout.Token;
if (SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().Any(m => m.Contracts.Count != 0))
    throw new InvalidDataException("A dynamic consumer must have no generated contract.");
var remote = SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
    SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("store"))));
var reader = SharpLinkAuthenticator.CreateClient(static _ =>
    ValueTask.FromResult<ReadOnlyMemory<byte>>("reader"u8.ToArray()));
var guest = SharpLinkAuthenticator.CreateClient(static _ =>
    ValueTask.FromResult<ReadOnlyMemory<byte>>("guest"u8.ToArray()));
await using var node = SharpLinkNode.CreateBuilder().UseGeneratedManifests([])
    .DialPipe("reader", args.Single()).Authenticate("reader", remote, reader)
    .DialPipe("guest", args.Single()).Authenticate("guest", remote, guest).Build();
await node.StartAsync(ct);
await using var session = await node.OpenSessionAsync("reader", ct);

long start = Stopwatch.GetTimestamp();
var entry = (await session.ListSchemasAsync(ct)).Single();
var document = await session.GetSchemaAsync(entry.ContractId, ct);
long discovery = Stopwatch.GetTimestamp() - start;
if (entry != document.Entry || entry.ContractName != "IStore" || entry.AssemblyHash.IsEmpty ||
    entry.PublisherEpoch == Guid.Empty)
    throw new InvalidDataException("Unexpected authorized schema.");
start = Stopwatch.GetTimestamp();
var view = SharpLinkDynamicClient.Create(session, document);
long creation = Stopwatch.GetTimestamp() - start;
start = Stopwatch.GetTimestamp();
await view.PrepareAsync(TimeSpan.FromSeconds(5), ct);
long binding = Stopwatch.GetTimestamp() - start;

await using (var restricted = await node.OpenSessionAsync("guest", ct))
{
    if ((await restricted.ListSchemasAsync(ct)).Count != 0)
        throw new InvalidDataException("A guest discovered a protected contract.");
    // An invisible service must be indistinguishable from an unregistered one
    // for both exact-ID discovery and attempted binding of a cached document.
    try
    {
        _ = await restricted.GetSchemaAsync(entry.ContractId, ct);
        throw new InvalidOperationException("A guest acquired a protected schema by ID.");
    }
    catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.NotFound) { }
    try
    {
        var leaked = SharpLinkDynamicClient.Create(restricted, document);
        await leaked.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        throw new InvalidOperationException("A cached document authorized the wrong tenant.");
    }
    catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.NotFound) { }
}

#if !EMITTED
if (RuntimeFeature.IsDynamicCodeSupported)
    throw new InvalidOperationException("Expected NativeAOT.");
#endif
start = Stopwatch.GetTimestamp();
#if EMITTED
using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
const DynamicBackend backend = DynamicBackend.Emit;
const DynamicValueShape shape = DynamicValueShape.Clr;
#else
using var plan = view.CreatePlan(DynamicExecutionPolicy.PreferEmit);
const DynamicBackend backend = DynamicBackend.Interpreted;
const DynamicValueShape shape = DynamicValueShape.Utf8JsonOrNode;
#endif
long planning = Stopwatch.GetTimestamp() - start;
start = Stopwatch.GetTimestamp();
var product = plan.BindMethod("ProductAsync");
var sum = plan.BindMethod("SumAsync");
var join = plan.BindMethod("JoinAsync");
var merge = plan.BindMethod("Merge");
long lookup = Stopwatch.GetTimestamp() - start;
foreach (var method in new[] { product, sum, join, merge })
    if (method.Backend != backend || method.ValueShape != shape ||
        (method.Reason == null) != (backend == DynamicBackend.Emit))
        throw new InvalidOperationException("Unexpected method backend.");

// Inspect the negotiated projection without referencing the contract assembly.
var methodSchema = merge.Schema;
var types = view.Schema.Types;
if (methodSchema.Kind != SchemaMethodKind.NamedStream || methodSchema.ParameterLayout != "svs" ||
    !methodSchema.HasCancellationToken || methodSchema.SignatureHash == 0 ||
    methodSchema.Streams is not [{ Slot: 0, Name: "left", IsNullable: false } left,
                                 { Slot: 1, Name: "right", IsNullable: false } right] ||
    types[left.TypeIndex] is not { Name: "Row", Fields: [{ Name: "Value", FieldId: 1 } member] } ||
    types[member.TypeIndex].Name != "int" || types[right.TypeIndex].Name != "int" ||
    types[methodSchema.RequestTypeIndex].Fields is not [{ Slot: 0, Name: "weights", IsNullable: true } weights] ||
    types[weights.TypeIndex].Name != "int[]")
    throw new InvalidDataException("Unexpected named-stream projection.");

start = Stopwatch.GetTimestamp();
string label = await ProductAsync();
long cold = Stopwatch.GetTimestamp() - start;
const int warmup = 100;
for (int i = 0; i < warmup; i++)
    if (await ProductAsync() != label) throw new InvalidDataException("Unary result changed.");
var samples = new long[100];
start = Stopwatch.GetTimestamp();
for (int i = 0; i < samples.Length; i++)
{
    long begin = Stopwatch.GetTimestamp();
    if (await ProductAsync() != label) throw new InvalidDataException("Unary result changed.");
    samples[i] = Stopwatch.GetTimestamp() - begin;
}
long steady = Stopwatch.GetTimestamp() - start;

#if !EMITTED
// Keep the negative control out of both the first plan and the timed calls.
try
{
    using var invalid = view.CreatePlan(DynamicExecutionPolicy.EmitRequired);
    throw new InvalidOperationException("EmitRequired succeeded without an Emit provider.");
}
catch (NotSupportedException error) when (error.Message.Contains("No Emit provider")) { }
#endif
var joined = new List<int>();
#if EMITTED
var inputs = new Dictionary<string, IAsyncEnumerable<object?>>
{
    ["right"] = Items<object?>(3, 4),
    ["left"] = Items<object?>(1, 2)
};
var total = (int)(await sum.InvokeClientStreamingAsync(sum.CreateArguments(5), inputs, ct))!;
var rowInputs = new Dictionary<string, IAsyncEnumerable<object?>>(inputs)
{
    ["left"] = Items<object?>(merge.Create(left.TypeIndex, 1), merge.Create(left.TypeIndex, 2))
};
var unweighted = (int)(await merge.InvokeClientStreamingAsync(merge.CreateArguments((object?)null), rowInputs, ct))!;
var weighted = (int)(await merge.InvokeClientStreamingAsync(merge.CreateArguments(new[] { 5, 7 }), rowInputs, ct))!;
var arguments = join.CreateArguments(5);
await ReadRowsAsync(() => join.InvokeDuplexAsync(arguments, inputs, ct), static value => (int)value!);
#else
var inputs = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>>
{
    ["right"] = Items<ReadOnlyMemory<byte>>("3"u8.ToArray(), "4"u8.ToArray()),
    ["left"] = Items<ReadOnlyMemory<byte>>("1"u8.ToArray(), "2"u8.ToArray())
};
var arguments = """{"offset":5}"""u8.ToArray();
var total = Number(await sum.InvokeUtf8ClientStreamingAsync(arguments, inputs, ct));
var rowInputs = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>>(inputs)
{
    ["left"] = Items<ReadOnlyMemory<byte>>("""{"Value":1}"""u8.ToArray(), """{"Value":2}"""u8.ToArray())
};
var unweighted = Number(await merge.InvokeUtf8ClientStreamingAsync("""{"weights":null}"""u8.ToArray(), rowInputs, ct));
var weighted = Number(await merge.InvokeUtf8ClientStreamingAsync("""{"weights":[5,7]}"""u8.ToArray(), rowInputs, ct));
await ReadRowsAsync(() => join.InvokeUtf8DuplexAsync(arguments, inputs, ct), Number);
#endif
Console.WriteLine($"{label} {total} {string.Join(',', joined)}");
Console.WriteLine(FormattableString.Invariant(
    $"{view.Schema.ContractId} {methodSchema.MethodId} {methodSchema.SignatureHash} {unweighted} {weighted}"));
Console.WriteLine(FormattableString.Invariant(
    $"{product.Backend} {Stopwatch.Frequency} {discovery} {creation} {binding} {planning} {lookup} {cold} {warmup} {steady}"));
Console.WriteLine(string.Join(" ", samples));
var runtime = $"net{Environment.Version.Major}.{Environment.Version.Minor}";
var mode = RuntimeFeature.IsDynamicCodeSupported ? "jit" : "nativeaot";
Console.WriteLine($"{runtime} {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier} {mode}");

// Only the active reader may dispatch. The verifier checks the host's Join
// count after the dormant and cancelled attempts in both peers.
async Task ReadRowsAsync<T>(Func<IAsyncEnumerable<T>> open, Func<T, int> decode)
{
    var output = open();
    await using var active = output.GetAsyncEnumerator(ct);
    await using var dormant = open().GetAsyncEnumerator(ct);
    using var cancel = new CancellationTokenSource();
    await using (var aborted = open().GetAsyncEnumerator(cancel.Token))
    {
        cancel.Cancel();
        try
        {
            _ = await aborted.MoveNextAsync();
            throw new InvalidDataException("A cancelled first read was admitted.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
    try
    {
        await using var duplicate = output.GetAsyncEnumerator(ct);
        throw new InvalidDataException("The output admitted two readers.");
    }
    catch (InvalidOperationException error) when (error is not ObjectDisposedException) { }

    if (!await active.MoveNextAsync()) throw new InvalidDataException("Missing duplex prefix.");
    joined.Add(decode(active.Current));
    plan.Dispose();
    try
    {
        _ = await dormant.MoveNextAsync();
        throw new InvalidDataException("A disposed plan admitted a dormant reader.");
    }
    catch (ObjectDisposedException) { }
    while (await active.MoveNextAsync()) joined.Add(decode(active.Current));
}

static async IAsyncEnumerable<T> Items<T>(T first, T last)
{
    yield return first;
    await Task.Yield();
    yield return last;
}

async ValueTask<string> ProductAsync()
{
#if EMITTED
    var dto = (ITuple)(await product.InvokeAsync(cancellationToken: ct))!;
    if (dto[0] != null || dto[1] is not Dictionary<string, string> labels || labels.Count != 1)
        throw new InvalidDataException("Incorrect emitted product.");
    return labels["tea"];
#else
    using var json = JsonDocument.Parse(await product.InvokeUtf8Async(cancellationToken: ct));
    var root = json.RootElement;
    var labels = root.GetProperty("Labels");
    if (root.GetProperty("Stock").ValueKind != JsonValueKind.Null || labels.EnumerateObject().Count() != 1)
        throw new InvalidDataException("Incorrect interpreted product.");
    return labels.GetProperty("tea").GetString()!;
#endif
}

#if !EMITTED
static int Number(byte[] bytes)
{
    using var json = JsonDocument.Parse(bytes);
    return json.RootElement.GetInt32();
}
#endif
