using System.Runtime.Loader;
using System.Text;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.Schema;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    public async Task EmittedRequestsUseAuthenticatedDiscoveryAndTheNativeSchemaBinding()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var service = new JsonGateway();
        var host = SchemaHost(SchemaManifest(), service)
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (request, _) =>
                ValueTask.FromResult(request.Payload.Span.SequenceEqual("reader"u8)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader", scopes: ["schema.read"]))
                    : SharpLinkAuthenticationResult.Reject())))
            .EnableSchemaIntrospection(options =>
            {
                options.Allow<IJsonGateway>();
                options.Authorize = static auth => auth.HasScope("schema.read");
            });
        var port = ((IPEndPoint)host.Transport!.LocalEndPoint!).Port;
        await using var server = host.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(
                static _ => ValueTask.FromResult<ReadOnlyMemory<byte>>("reader"u8.ToArray())))
            .BuildSchemaOnlyClient();
        await client.ConnectAsync(ct);
        var view = await SharpLinkDynamicClient.CreateAsync(client, "IJsonGateway", ct);
        using var emit = new SharpLinkEmitClient(view);
        int Args(string name) => view.Schema.Methods.Single(m => m.Name == name).RequestTypeIndex;
        var request = emit.Create(Args("AddAsync"), 19, 23);
        var calls = Enumerable.Range(0, 8).Select(_ => emit.InvokeAsync("AddAsync", request, cancellationToken: ct).AsTask());
        Ensure((await Task.WhenAll(calls)).All(result => result is 42) && service.AddCalls == 8,
            "concurrent calls using a single immutable argument vector");
        var label = emit.Create(Args("LabelAsync"), "茶", 7);
        var metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("tenant", "emit"));
        Ensure(await emit.InvokeAsync("LabelAsync", label, metadata, ct) is "茶/7/reader/emit",
            "framed string before inline integer, with metadata and authentication");
        Ensure(await emit.InvokeAsync("NotifyAsync", emit.Create(Args("NotifyAsync"), 5), cancellationToken: ct) is null,
            "one-way result");
        await WaitUntilAsync(() => Volatile.Read(ref service.Observed) == 5);

        using var other = new SharpLinkEmitClient(view);
        Ensure(await CaptureExceptionAsync(other.InvokeAsync("AddAsync", request, cancellationToken: ct).AsTask())
            is SharpLinkException { Code: SharpLinkErrorCode.InvalidArgument }, "reject a different cache's DTO");
        Ensure(await CaptureExceptionAsync(emit.InvokeAsync("RangeAsync", request, cancellationToken: ct).AsTask())
            is SharpLinkException { Code: SharpLinkErrorCode.InvalidArgument }, "reject a streaming shape");

        var stale = CachedSchema(new SchemaRevision(SchemaManifest(), subset: false));
        using var previous = new SharpLinkEmitClient(SharpLinkDynamicClient.Create(client, stale));
        await RejectStaleSchemaAsync(previous.InvokeAsync("AddAsync",
            previous.Create(Args("AddAsync"), 1, 2), cancellationToken: ct).AsTask());
        Ensure(service.AddCalls == 8, "no dispatch for an invalid DTO or stale owner");
    }

    [Test]
    public async Task SelectedEmitMethodsKeepTheirOriginalIndicesAndRejectOtherMethodsBeforeDispatch()
    {
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1).UseRequestTimeout().BuildSchemaOnlyClient();
        var document = CachedSchema(SchemaManifest());
        var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span);
        var add = schema.Methods.Single(m => m.Name == "AddAsync");
        var extra = schema.Types.Count;
        var mixed = schema with
        {
            Types = [.. schema.Types, new("opaque", K.DotNetGuid, false),
                new("nested", K.GeneratedArray, false, ElementTypeIndex: extra)],
            Methods = [.. schema.Methods, new("OtherAsync", 101, 123UL, add.RequestTypeIndex, add.ResponseTypeIndex),
                new("MixedAsync", 102, 124UL, add.RequestTypeIndex, extra + 1)]
        };
        var view = SharpLinkDynamicClient.Create(client, document with { Utf8Json = SharpLinkSchemaCodec.Encode(mixed) });
        using var full = new SharpLinkEmitClient(view);
        using var mixedMethods = SharpLinkEmitClient.ForMethods(view, "AddAsync", "MixedAsync", "RangeAsync");
        Ensure(full.GetValueType(extra) == typeof(Guid) && mixedMethods.GetValueType(extra + 1) == typeof(Guid[]),
            "compile transitive CLR scalar and generated collection");
        Ensure(mixedMethods.BindMethod("RangeAsync").Backend == DynamicBackend.Emit, "select server stream");
        Ensure(CaptureException(() => SharpLinkEmitClient.ForMethods(view, "addAsync").Dispose())
            is SharpLinkException { Code: SharpLinkErrorCode.Unimplemented }, "case-sensitive method names");
        Ensure(CaptureException(() => SharpLinkEmitClient.ForMethods(view).Dispose()) is ArgumentException
            && CaptureException(() => SharpLinkEmitClient.ForMethods(view, "AddAsync", "AddAsync").Dispose())
                is ArgumentException, "select a nonempty set");

        string[] names = ["AddAsync"];
        using var selected = SharpLinkEmitClient.ForMethods(view, names);
        names[0] = "OtherAsync";
        var args = selected.Create(add.RequestTypeIndex, 1, 2);
        Ensure(await CaptureExceptionAsync(selected.InvokeAsync("OtherAsync", args).AsTask()) is NotSupportedException,
            "unselected method even with identical argument and result types");
        var label = schema.Methods.Single(m => m.Name == "LabelAsync");
        Ensure(CaptureException(() => selected.Create(label.RequestTypeIndex, "test", 7)) is NotSupportedException
            && CaptureException(() => selected.GetCodec(extra)) is NotSupportedException, "no unselected codecs");
    }

    [Test]
    public async Task EmittedDtoCodecsMatchTheInterpreterAndRejectMalformedPayloads()
    {
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1).UseRequestTimeout().BuildSchemaOnlyClient();
        var document = CachedSchema(SchemaManifest());
        var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span);
        int n = schema.Types.Count;
        var types = new List<SchemaTypeDescriptor>(schema.Types)
        {
            new("int", K.Int32), new("long", K.Int64), new("double", K.Float64),
            new("string", K.String), new("bytes", K.Bytes), new("labels", K.Array, ElementTypeIndex: n + 3),
            new("tiny", K.Struct, Fields: [new(0, "a", n), new(1, "b", n), new(2, "c", n + 1)]),
            new("order", K.Struct, Fields: [new(0, "id", n + 1), new(1, "text", n + 3),
                new(2, "amount", n + 2), new(3, "tags", n + 5)]),
            new("bulk", K.Struct, Fields: [new(0, "id", n + 1), new(1, "text", n + 3), new(2, "data", n + 4)]),
            new("System.IO.File, Remote.dll", K.GeneratedClass, false, Fields:
                [new(0, "Delete", n, 3), new(1, "nested", n + 6, 7, IsLengthDelimited: true)]),
            new("utc", K.Timestamp), new("uuid", K.Uuid),
            new("ids", K.Struct, Fields: [new(0, "when", n + 10), new(1, "id", n + 11)]),
            new("numbers", K.GeneratedArray, false, ElementTypeIndex: n),
            new("numbersDto", K.GeneratedStruct, false, Fields: [new(0, "numbers", n + 13, 2, IsLengthDelimited: true)]),
            new("multiByteKey", K.GeneratedStruct, false, Fields: [new(0, "value", n, 16)]),
            new("single", K.Float32)
        };
        SharpLinkDynamicClient View() => SharpLinkDynamicClient.Create(client, document with
        {
            Utf8Json = SharpLinkSchemaCodec.Encode(schema with
            {
                Types = types,
                Methods = [.. schema.Methods, .. Enumerable.Range(n, types.Count - n).Select(i =>
                    new SchemaMethodDescriptor($"Read{i}", 1000 + i, (ulong)(1000 + i), -1, i))]
            })
        });
        SharpLinkEmitClient Compile() => new(View());
        using var emit = Compile();
        var tiny = emit.Create(n + 6, 1, -2, 3L);
        var order = emit.Create(n + 7, 4L, "茶", 3.25, Enumerable.Repeat("x", 10).ToArray());
        var data = new byte[4096];
        data[^1] = 255;
        var bulk = emit.Create(n + 8, 5L, "bulk", data);
        var tagged = emit.Create(n + 9, 6, tiny);
        Ensure(tagged.GetType().Name == $"Dto{n + 9}", "remote labels never become CLR names");
        Verify(n + 6, tiny, "[1,-2,3]");
        Verify(n + 7, order, """[4,"茶",3.25,["x","x","x","x","x","x","x","x","x","x"]]""");
        Verify(n + 8, bulk, $"[5,\"bulk\",\"{Convert.ToBase64String(data)}\"]");
        Verify(n + 9, tagged, "[6,[1,-2,3]]");
        var id = new PortableUuid(new Guid("01234567-89ab-cdef-0123-456789abcdef"));
        Verify(n + 12, emit.Create(n + 12, new PortableTimestamp(DateTime.UnixEpoch), id),
            """["1970-01-01T00:00:00Z","01234567-89ab-cdef-0123-456789abcdef"]""");
        Verify(n + 14, emit.Create(n + 14, new[] { 1, 2, 3 }), "[[1,2,3]]");
        Verify(n + 14, emit.Create(n + 14, new int[127]), "[[" + string.Join(",", new int[127]) + "]]");
        Verify(n + 15, emit.Create(n + 15, 42), "[42]");
        Reject(n + 13, [0x80, 0]); // Null array
        Reject(n + 13, [0x81, 0]); // Empty array
        Reject(n + 15, [0x83, 0x81, 0, 42, 0, 0, 0, 0]); // Field ID 16, fixed4
        Reject(n + 15, [0x83, 1, 42, 0, 0, 0, 0x80, 0]); // Terminator
        foreach (var value in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity })
            RejectFloat(n + 16, value, BitConverter.GetBytes(value));
        foreach (var value in new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity })
            RejectFloat(n + 2, value, BitConverter.GetBytes(value));
        Ensure(CaptureException(() => emit.Create(n + 6, 1, 2, 3)) is SharpLinkException
        { Code: SharpLinkErrorCode.InvalidArgument }, "no implicit conversion from int to long");
        Ensure(CaptureException(() => emit.Create(n + 7, 4L, null, 3.25, Array.Empty<string>())) is SharpLinkException
        { Code: SharpLinkErrorCode.InvalidArgument }, "non-nullable field");

        types.Add(new("opaque", K.DotNetGuid, false));
        using (var extended = Compile())
            Ensure(extended.GetValueType(types.Count - 1) == typeof(Guid), "CLR Guid in an additional method");
        types[^1] = new("wide", K.Struct, Fields: Enumerable.Range(0, 129)
            .Select(i => new SchemaFieldDescriptor(i, $"field{i}", n)).ToArray());
        Ensure(CaptureException(() => Compile().Dispose()) is SharpLinkException
        { Code: SharpLinkErrorCode.ResourceExhausted }, "bounded code generation");

        using var subset = SharpLinkEmitClient.ForMethods(View(), "AddAsync");
        Ensure(CaptureException(() => subset.GetCodec(types.Count - 1)) is NotSupportedException,
            "unrelated wide DTOs do not consume the selected compilation budget");
        using var plan = View().CreatePlan(DynamicExecutionPolicy.PreferEmit, new SharpLinkEmitProvider());
        var wide = plan.BindMethod($"Read{types.Count - 1}");
        Ensure(wide.Backend == DynamicBackend.Interpreted && wide.Reason!.Contains(wide.Schema.Name) &&
            plan.BindMethod("AddAsync").Backend == DynamicBackend.Emit, "per-method selection reports the failing path");

        void RejectFloat(int index, object value, byte[] payload)
        {
            Reject(index, payload);
            Ensure(CaptureException(() => emit.GetCodec(index).Serialize(value, new ArrayBufferWriter<byte>()))
                is SharpLinkException { Code: SharpLinkErrorCode.InvalidArgument }, "nonfinite outbound value");
        }

        void Reject(int index, byte[] payload)
        {
            using var writer = new System.Text.Json.Utf8JsonWriter(new ArrayBufferWriter<byte>());
            Ensure(CaptureException(() => StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(
                payload, schema with { Types = types }, index, writer)) is SharpLinkException
            { Code: SharpLinkErrorCode.ProtocolViolation }, "interpreter rejected malformed value");
            Ensure(CaptureException(() => emit.GetCodec(index).Deserialize(new ReadOnlySequence<byte>(payload)))
                is SharpLinkException { Code: SharpLinkErrorCode.DataLoss }, "Emit rejected the same value");
        }

        void Verify(int index, ITuple value, string json)
        {
            var codec = emit.GetCodec(index);
            Ensure(ReferenceEquals(codec, emit.GetCodec(index)), "one codec per node");
            var expected = new ArrayBufferWriter<byte>();
            StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(
                Encoding.UTF8.GetBytes(json), schema with { Types = types }, index, expected);
            var output = new ArrayBufferWriter<byte>();
            codec.Serialize(value, output);
            Ensure(output.WrittenSpan.SequenceEqual(expected.WrittenSpan), "interpreter byte parity");
            var decoded = codec.Deserialize(new ReadOnlySequence<byte>(output.WrittenMemory));
            Ensure(decoded is ITuple tuple && tuple.Length == value.Length, "decoded tuple");
            var copy = new ArrayBufferWriter<byte>();
            codec.Serialize(decoded, copy);
            Ensure(copy.WrittenSpan.SequenceEqual(expected.WrittenSpan), "binary round trip");
            var shortInput = new ReadOnlySequence<byte>(output.WrittenMemory[..^1]);
            Ensure(CaptureException(() => codec.Deserialize(shortInput)) is SharpLinkException
            { Code: SharpLinkErrorCode.DataLoss }, "truncated data");
            output.Write(new byte[] { 0 });
            Ensure(CaptureException(() => codec.Deserialize(new ReadOnlySequence<byte>(output.WrittenMemory)))
                is SharpLinkException { Code: SharpLinkErrorCode.DataLoss }, "trailing data");
        }
    }

    [Test]
    public async Task DisposingEmitReleasesTheAssemblyWhileTheDynamicViewStaysAlive()
    {
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1).UseRequestTimeout().BuildSchemaOnlyClient();
        var view = SharpLinkDynamicClient.Create(client, CachedSchema(SchemaManifest()));
        var (disposed, context, assembly, type) = UseCollectibleDto(view);
        for (var attempt = 0; attempt < 20 && (context.IsAlive || assembly.IsAlive || type.IsAlive); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10);
        }
        Ensure(!context.IsAlive && !assembly.IsAlive && !type.IsAlive,
            $"Expected Emit unload. Still alive: context={context.IsAlive}, assembly={assembly.IsAlive}, type={type.IsAlive}");
        Ensure(CaptureException(() => disposed.GetCodec(0)) is ObjectDisposedException, "disposed cache is closed");
        disposed.Dispose();
        GC.KeepAlive(view);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (SharpLinkEmitClient, WeakReference, WeakReference, WeakReference) UseCollectibleDto(SharpLinkDynamicClient view)
    {
        var ambient = AssemblyLoadContext.CurrentContextualReflectionContext;
        var suppressed = ExecutionContext.IsFlowSuppressed();
        using var emit = new SharpLinkEmitClient(view);
        Ensure(AssemblyLoadContext.CurrentContextualReflectionContext == ambient &&
            ExecutionContext.IsFlowSuppressed() == suppressed, "restore the caller's execution context");
        var index = view.Schema.Methods.Single(m => m.Name == "AddAsync").RequestTypeIndex;
        var arguments = emit.Create(index, 1, 2);
        var codec = emit.GetCodec(index);
        var buffer = new ArrayBufferWriter<byte>();
        codec.Serialize(arguments, buffer);
        Ensure(codec.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory)) is ITuple pair && pair[1] is 2,
            "exercise compiled delegates before collection");
        var type = arguments.GetType();
        var context = AssemblyLoadContext.GetLoadContext(type.Assembly)!;
        Ensure(context.IsCollectible && type.Assembly.IsCollectible, "collectible code and context");
        return (emit, new WeakReference(context), new WeakReference(type.Assembly), new WeakReference(type));
    }
}
