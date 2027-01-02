using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.Schema;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink;

internal static class CodecVectorExchange
{
    internal static async Task RunAsync(SharpLinkSchemaDocument document, ProcessStartInfo start, string expectedTag)
    {
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 1)
            .UseRequestTimeout().BuildSchemaOnlyClient();
        SchemaTypeDescriptor[] types =
        [
            new("int", K.Int32),
            new("int?", K.Nullable, ElementTypeIndex: 0),
            new("int?", K.BuiltInNullable, false, 0),
            new("System.Collections.Immutable.ImmutableArray<int>", K.Array, false, 0),
            new("optional", K.GeneratedNullable, false, 3),
            new("Uuid", K.Uuid),
            new("Guid", K.DotNetGuid, false),
            new("Timestamp", K.Timestamp),
            new("DateTime", K.DotNetDateTime, false),
            new("Rank", K.Enum, ElementTypeIndex: 0),
            new("string", K.String),
            new("string", K.GeneratedString, false),
            new("string?[]", K.GeneratedArray, false, 11, ElementNullable: true),
            new("packed", K.Map, ElementTypeIndex: 10, KeyTypeIndex: 10),
            new("int[]", K.Array, ElementTypeIndex: 0),
            new("framed", K.GeneratedMap, false, 14, KeyTypeIndex: 11),
            new("int[][]", K.GeneratedArray, false, 14),
            new("byte[]", K.Bytes)
        ];
        var schema = SharpLinkSchemaCodec.Decode(document.Utf8Json.Span) with
        {
            Types = types,
            Enums = null,
            Methods = Enumerable.Range(0, types.Length)
                .Select(i => new SchemaMethodDescriptor($"Read{i}", 1 + i, (ulong)(1 + i), -1, i)).ToArray()
        };
        var view = SharpLinkDynamicClient.Create(client, document with { Utf8Json = SharpLinkSchemaCodec.Encode(schema) });
        using var emit = new SharpLinkEmitClient(view);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.ArgumentList.Add("--layout-echo");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch static codecs.");
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            var tag = await process.StandardOutput.ReadLineAsync(ct);
            Ensure(tag == expectedTag, $"Incorrect static codec environment: {tag}");
            Console.WriteLine(tag);

            // All expected bytes are independent fixtures, including unused bytes in the null layouts.
            await Check("aligned", 1, 7, "7", "01000000 07000000");
            await Check("aligned-null", 1, null, "null", "00000000 00000000");
            await Check("fixed", 2, 7, "7", "01 07000000");
            await Check("fixed-null", 2, null, "null", "00 00000000");
            await Check("optional-absent", 4, null, "null", "00");
            await Check("optional-default", 4, new EmitImmutableArray(null), """{"$default":true}""", "01 FFFFFFFF");
            await Check("optional-empty", 4, new EmitImmutableArray(Array.Empty<int>()), "[]", "01 00000000");
            await Check("optional-value", 4, new EmitImmutableArray(new[] { 7 }), "[7]", "01 01000000 07000000");

            var guid = new Guid("00112233-4455-6677-8899-aabbccddeeff");
            const string id = "\"00112233-4455-6677-8899-aabbccddeeff\"";
            await Check("uuid", 5, new PortableUuid(guid), id, "0011223344556677 8899AABBCCDDEEFF");
            await Check("guid", 6, guid, id, "3322110055447766 8899AABBCCDDEEFF");
            var utc = new DateTime(1, DateTimeKind.Utc);
            const string instant = "\"0001-01-01T00:00:00.0000001Z\"";
            await Check("timestamp", 7, new PortableTimestamp(utc), instant, "0100000000000000");
            await Check("datetime", 8, utc, instant, "0100000000000040");
            await Check("minimum", 9, int.MinValue, "-2147483648", "00000080");
            await Check("maximum", 9, int.MaxValue, "2147483647", "FFFFFF7F");

            await Check("utf8", 10, "A茶🍎", "\"A茶🍎\"", "F7FFFFFF 04000000 41E88CB6F09F8D8E");
            await Check("utf16", 11, "A茶🍎", "\"A茶🍎\"", "08000000 410036833CD84EDF");
            await Check("strings", 12, new string?[] { "", null, "A" }, """["",null,"A"]""",
                "04 04000000 00000000 04000000 FFFFFFFF 06000000 02000000 4100");
            await Check("strings-empty", 12, Array.Empty<string?>(), "[]", "01");
            await Check("nested", 16, new int[][] { [], [int.MinValue, int.MaxValue] },
                "[[],[-2147483648,2147483647]]", "03 04000000 00000000 0C000000 02000000 00000080 FFFFFF7F");
            await Check("bytes-empty", 17, Array.Empty<byte>(), "\"\"", "00000000");
            await Check("bytes", 17, new byte[] { 0, 255, 16 }, "\"AP8Q\"", "03000000 00FF10");
            await Check("packed-map", 13, new Dictionary<string, string> { ["K"] = "", ["k"] = "茶" },
                """{"K":"","k":"茶"}""", "02000000 FEFFFFFF 01000000 4B 00000000 FEFFFFFF 01000000 6B FCFFFFFF 01000000 E88CB6");
            await Check("framed-map", 15, new Dictionary<string, int[]> { ["z"] = [7], ["a"] = [] },
                """{"z":[7],"a":[]}""", "03 06000000 02000000 7A00 08000000 01000000 07000000 " +
                "06000000 02000000 6100 04000000 00000000");

            // Null and duplicate generated keys, impossible counts and a bogus nested length.
            Invalid(15, "02 04000000 FFFFFFFF 04000000 00000000");
            Invalid(15, "03 06000000 02000000 7A00 08000000 01000000 07000000 06000000 02000000 7A00 04000000 00000000");
            Invalid(14, "FFFFFF7F");
            Invalid(16, "02 FFFFFF7F 00000000");
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            Ensure(process.ExitCode == 0 && await process.StandardOutput.ReadLineAsync(ct) is null,
                "Unexpected static codec process exit or trailing data.");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            var log = await errors;
            if (log.Length != 0) Console.Error.WriteLine(log);
        }

        static void Ensure(bool valid, string message)
        {
            if (!valid) throw new InvalidDataException(message);
        }

        void Invalid(int index, string hex)
        {
            var bytes = Convert.FromHexString(hex.Replace(" ", ""));
            Reject(index, bytes);
            try { _ = emit.GetCodec(index).Deserialize(new ReadOnlySequence<byte>(bytes)); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DataLoss) { return; }
            throw new InvalidDataException($"Emit accepted {hex}.");
        }

        void Reject(int index, byte[] invalid)
        {
            using var writer = new Utf8JsonWriter(Stream.Null);
            try { StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(invalid, view.Schema, index, writer); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation) { return; }
            throw new InvalidDataException($"Interpreter accepted {Convert.ToHexString(invalid)} for type {index}.");
        }

        async Task Check(string name, int index, object? value, string json, string hex)
        {
            var vector = Convert.FromHexString(hex.Replace(" ", ""));
            var fromJson = new ArrayBufferWriter<byte>(vector.Length + 16);
            fromJson.GetSpan().Fill(0xCC);
            StreamingJsonSharpPackTranscoder.TranscodeJsonToBinary(Encoding.UTF8.GetBytes(json), view.Schema, index, fromJson);
            Ensure(fromJson.WrittenSpan.SequenceEqual(vector), $"Interpreter mismatch for {name}.");

            // Send the actual encoded value, then decode the static process's independently re-encoded bytes.
            await process.StandardInput.WriteLineAsync($"{name} {Convert.ToHexString(fromJson.WrittenSpan)}".AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
            var response = await process.StandardOutput.ReadLineAsync(ct);
            Ensure(response is not null && response.StartsWith(name + " ", StringComparison.Ordinal), $"Missing echo for {name}.");
            var echoed = Convert.FromHexString(response![(name.Length + 1)..]);
            Ensure(echoed.AsSpan().SequenceEqual(vector), $"Static codec mismatch for {name}.");
            // Give both backends the bytes returned by the static process, including every split for Emit.
            var fromEmit = CodecVectorChecks.RoundTrip(name, emit.GetCodec(index), value, echoed);
            Ensure(fromJson.WrittenSpan.SequenceEqual(fromEmit), $"Interpreter and Emit disagree for {name}.");
            var result = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(result))
                StreamingJsonSharpPackTranscoder.TranscodeBinaryToJson(echoed, view.Schema, index, writer);
            using var actual = JsonDocument.Parse(result.WrittenMemory);
            using var expected = JsonDocument.Parse(json);
            Ensure(JsonElement.DeepEquals(expected.RootElement, actual.RootElement), $"Wrong decoded value for {name}.");

            for (var length = 0; length < vector.Length; length++) Reject(index, vector[..length]);
            Reject(index, [.. vector, 0]);
            Console.WriteLine($"{name} layout={WireShape.Get(view.Schema, index).LayoutId} {Convert.ToHexString(echoed)}");
        }
    }
}
