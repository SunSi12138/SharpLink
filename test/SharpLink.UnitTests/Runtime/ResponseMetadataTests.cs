using System.IO.Pipelines;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Runtime;

public sealed class ResponseMetadataTests
{
    [Test]
    public async Task RetainedWriterCannotTargetARecycledSlotOrChangeAnAlreadyPreparedFrame()
    {
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "response-metadata", input.Reader, output.Writer, RpcSessionTestFixture.ServerOptions());
        try
        {
            var facts = new SharpLinkCallContextValue(session.Id, null, null, default, TimeProvider.System);
            var entry = new RpcGeneratedEntryDeadline(in facts);
            var first = session.BindResponseMetadata(1, RpcMethodKind.Unary, in entry).GetCallContextValue();
            session.ReleaseResponseMetadata(1);
            var second = session.BindResponseMetadata(1, RpcMethodKind.Unary, in entry).GetCallContextValue();
            Reject(() => first.SetResponseHeaders(Label("stale")));
            Reject(() => second.SetResponseTrailers(Label("wrong kind")));
            second.SetResponseHeaders(Label("fresh"));
            Reject(() => second.SetResponseHeaders(Label("duplicate")));

            var response = Prepare(session, 1);
            Require((response.Flags & ProtocolV2FrameFlags.HasMetadata) != 0 &&
                response.Headers?[0].Value == "fresh" && response.Body == 42);
            session.ReleaseResponseMetadata(1);

            var empty = session.BindResponseMetadata(3, RpcMethodKind.Unary, in entry).GetCallContextValue();
            empty.SetResponseHeaders(new SharpLinkMetadata());
            var plain = Prepare(session, 3);
            Require(plain.Flags == ProtocolV2FrameFlags.None && plain.Headers is null && plain.Body == 42);
            Reject(() => empty.SetResponseHeaders(Label("too late")));
            session.ReleaseResponseMetadata(3);
        }
        finally
        {
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    [Test]
    public async Task ContextOnlyCallsReuseEverySlotAfterWarmup()
    {
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "response-slots", input.Reader, output.Writer, RpcSessionTestFixture.ServerOptions());
        try
        {
            var facts = new SharpLinkCallContextValue(session.Id, null, null, default, TimeProvider.System);
            var entry = new RpcGeneratedEntryDeadline(in facts);
            RentAndReturn(session, in entry);
            RentAndReturn(session, in entry);
            var before = GC.GetAllocatedBytesForCurrentThread();
            RentAndReturn(session, in entry);
            Require(GC.GetAllocatedBytesForCurrentThread() == before);
        }
        finally
        {
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }

        static void RentAndReturn(RpcSession session, in RpcGeneratedEntryDeadline entry)
        {
            for (var id = 1; id <= 64; id++)
                _ = session.BindResponseMetadata(id, RpcMethodKind.Unary, in entry);
            for (var id = 1; id <= 64; id++)
                session.ReleaseResponseMetadata(id);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void LocalReadLimitRejectsOversizeMetadataEvenWhenNoClientObserverIsInstalled(bool trailers)
    {
        var frame = new ArrayBufferWriter<byte>();
        if (trailers)
            ProtocolV3FrameWriter.WriteStreamCompleteFrame(frame, 1, 0, Label("too big"));
        else
            ProtocolV3FrameWriter.WriteResponseFrame(frame, 1, new byte[] { 42 }, responseMetadata: Label("too big"));
        var buffer = new ReadOnlySequence<byte>(frame.WrittenMemory);
        try
        {
            ProtocolV2FrameParser.TryReadFrame(ref buffer, new SharpLinkProtocolOptions { MaxMetadataBytes = 2 },
                out _, out _);
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation) { return; }
        throw new InvalidOperationException("The receiver accepted oversized metadata.");
    }

    private static (ProtocolV2FrameFlags Flags, SharpLinkMetadata? Headers, byte Body) Prepare(RpcSession session, long id)
    {
        var writer = session.RentFrameWriter();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, unchecked((ulong)id)))
        {
            writer.GetSpan(1)[0] = 42;
            writer.Advance(1);
        }
        var frame = session.PrepareOutboundFrame(writer, default);
        try
        {
            var buffer = new ReadOnlySequence<byte>(frame.WrittenMemory);
            var limits = session.RuntimeContext.Protocol;
            Require(ProtocolV2FrameParser.TryReadFrame(ref buffer, limits, out var header, out var payload));
            var metadata = ProtocolV3FrameParser.ReadOptionalMetadata(ref payload, header.Flags, limits.MaxMetadataBytes);
            Require(buffer.IsEmpty && payload.Length == 1);
            return (header.Flags, metadata, payload.FirstSpan[0]);
        }
        finally { session.RuntimeContext.Buffers.Return(frame); }
    }

    private static SharpLinkMetadata Label(string value) => new(new KeyValuePair<string, string>("tag", value));

    private static void Reject(Action invalidWrite)
    {
        try { invalidWrite(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Invalid metadata mutation was accepted.");
    }

    private static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Incorrect response metadata frame.");
    }
}
