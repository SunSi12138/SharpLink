using System.Buffers;
using SharpLink.Abstractions.Generated;
#if ABSTRACTIONS
if (SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().Count != 0)
    throw new InvalidOperationException("Unexpected generated manifest.");
#elif RUNTIME
var options = new SharpLink.Runtime.SharpLinkRuntimeOptions();
if (options.FlowControl.MaxPreCreditSerializedBytes <= 0)
    throw new InvalidOperationException("Expected a positive pre-credit budget.");
#elif SCHEMA
using SharpLink.Schema;
var contract = new SharpLinkContractSchema("IStore", "1", 42, [new("int", SchemaTypeKind.Int32)], []);
var decoded = SharpLinkSchemaCodec.Decode(SharpLinkSchemaCodec.Encode(contract));
if (decoded.ContractId != contract.ContractId || decoded.Types.Single().Kind != SchemaTypeKind.Int32)
    throw new InvalidOperationException("Schema round trip failed.");
#elif SHARPPACK
using var scope = new SharpLink.Serializer.SharpPack.SharpPackRpcCodecAdapter().CreateScope();
var codec = scope.CreateCodec<int>();
var buffer = new ArrayBufferWriter<byte>();
codec.Serialize(42, buffer);
if (codec.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory)) != 42)
    throw new InvalidOperationException("SharpPack round trip failed.");
#elif ZSTD
var provider = new SharpLink.Compression.Zstd.SharpLinkZstdCompressionProvider();
var input = new byte[1024];
var packed = new ArrayBufferWriter<byte>();
var decoded = new ArrayBufferWriter<byte>();
if (!provider.TryCompress(new ReadOnlySequence<byte>(input), packed, input.Length))
    throw new InvalidOperationException("Zstd compression failed.");
provider.Decompress(new ReadOnlySequence<byte>(packed.WrittenMemory), decoded, input.Length);
if (!decoded.WrittenSpan.SequenceEqual(input))
    throw new InvalidOperationException("Zstd round trip failed.");
#else
#error Missing standalone package probe.
#endif
