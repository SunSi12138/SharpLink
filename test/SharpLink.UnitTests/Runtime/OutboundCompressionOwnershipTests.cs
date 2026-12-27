using System.IO.Pipelines;
using static SharpLink.UnitTests.Runtime.BackpressuredSendOwnershipTests;

namespace SharpLink.UnitTests.Runtime;

public sealed class OutboundCompressionOwnershipTests
{
    [Test]
    [Arguments("send", "return")]
    [Arguments("flush", "return")]
    [Arguments("backpressure", "return")]
    [Arguments("prepare", "return")]
    [Arguments("prepare", "provider")]
    [Arguments("send", "declined")]
    [Arguments("flush", "invalid-compressed")]
    public async Task FailedPreparationMustReleaseEachWriterOnceAndPreserveBothFailures(string path, string failure)
    {
        var provider = new CompressionProbe(failure);
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.Compression.Providers.Add(provider))
            .Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe();
        try
        {
            await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
                "compression-ownership", input.Reader, output.Writer,
                RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
            RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.Compression,
                compressionBinding: context.Compression.ProviderBindings[0]);

            var original = new ReturnGateWriter(throwOnReturn: failure != "invalid-compressed");
            original.ReleaseReturn();
            using (original.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, 1))
            {
                original.GetSpan(4096)[..4096].Clear();
                original.Advance(4096);
            }
            // Declining compression leaves the original for validation. Otherwise
            // the candidate inherits the bad magic and owns the validation error.
            if (failure is "declined" or "invalid-compressed")
                original.WrittenSpan[0] ^= 1;

            IRpcByteBufferWriter? prepared = null;
            Exception? observed = null;
            try
            {
                switch (path)
                {
                    case "send":
                        session.SendPacket(original);
                        break;
                    case "flush":
                        await session.SendPacketAndFlushAsync(original);
                        break;
                    case "backpressure":
                        await session.SendPacketWithBackpressureAsync(original);
                        break;
                    case "prepare":
                        prepared = session.PrepareOutboundFrame(original, default);
                        break;
                }
            }
            catch (Exception error) { observed = error; }

            if (prepared is not null)
            {
                context.Buffers.Return(prepared);
                throw new InvalidOperationException("preparation unexpectedly succeeded");
            }
            Ensure(original.ReturnCount == 1 && provider.Candidate is { } candidate &&
                context.Buffers.CountRetainedCopiesForTests(candidate) == 1,
                "release the original once and recover the exact compression candidate");
            Ensure(observed is not null && session.QueuedSendBytes == 0, "reject before admission");
            if (failure == "return")
            {
                Ensure(ReferenceEquals(observed, original.ReturnFailure), "preserve the original return failure");
            }
            else if (failure == "invalid-compressed")
            {
                Ensure(observed is InvalidOperationException, "validate the compressed replacement");
            }
            else
            {
                Ensure(observed is AggregateException { InnerExceptions: [var primary, var cleanup] } &&
                    ReferenceEquals(cleanup, original.ReturnFailure) &&
                    (failure == "provider"
                        ? primary is SharpLinkCompressionProviderException &&
                            ReferenceEquals(primary.InnerException, provider.Failure)
                        : primary is InvalidOperationException && !ReferenceEquals(primary, cleanup)),
                    "preserve the preparation failure followed by the original writer's return failure");
            }

            var next = session.RentFrameWriter();
            using (next.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, 2))
                next.Write(new byte[1]);
            await session.SendPacketAndFlushAsync(next).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                var remaining = read.Buffer;
                Ensure(ProtocolV2FrameParser.TryReadFrame(ref remaining, context.Protocol, out var header, out _) &&
                    header.Type == ProtocolV2FrameType.Response && header.RequestId == 2 && remaining.IsEmpty,
                    "only the next accepted frame may reach the wire");
            }
            finally { output.Reader.AdvanceTo(read.Buffer.End); }
        }
        finally
        {
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    private sealed class CompressionProbe(string failure) : ISharpLinkCompressionProvider
    {
        private readonly TestCompressionProvider _provider = new();
        internal IOException Failure { get; } = new("compression failed");
        internal IRpcByteBufferWriter? Candidate { get; private set; }
        public string WireProfile => _provider.WireProfile;

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            Candidate = (IRpcByteBufferWriter)output;
            if (failure == "provider")
                throw Failure;
            return failure != "declined" && _provider.TryCompress(input, output, maxOutputBytes, cancellationToken);
        }

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
            => _provider.Decompress(input, output, maxOutputBytes, cancellationToken);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
