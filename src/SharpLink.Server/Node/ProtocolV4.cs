using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace SharpLink;

internal enum PeerOp : byte
{
    Hello, Ack, Bind, BindAck, Request, Response, Cancel, Item, End, Credit,
    GoAway, Drained, Release, Invalidate, Ping, Pong, Control
}

// Uncompressed payloads can stay in their context-owned codec writer.
// The logical invocation and every accepted physical write each own a reference.
internal sealed class PeerPayload(IRpcBufferWriterPool pool, IRpcByteBufferWriter buffer) : IDisposable
{
    internal const int Threshold = 64 * 1024;

    // A separate owner and envelope cost more than copying a few bytes.
    // For smaller frames also avoid pinning a large scratch writer behind
    // a small payload while the physical write or a retry is outstanding.
    internal static bool ShouldRetain(IRpcByteBufferWriter writer)
    {
        var length = writer.WrittenCount;
        return length >= Threshold || length >= 64 && writer.Capacity <= 4 * length;
    }

    private int _owners = 1;
    internal readonly int Length = buffer.WrittenCount;
    internal ReadOnlyMemory<byte> Bytes => buffer.WrittenMemory;

    internal void Retain()
    {
        if (Interlocked.Increment(ref _owners) <= 1) throw new ObjectDisposedException(nameof(PeerPayload));
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _owners) == 0) pool.Return(buffer);
    }
}

internal readonly record struct PeerFrame(PeerOp Kind, byte Origin, long Id, byte[] Body, PeerPayload? Tail = null)
{
    internal const int MaxStreamCredit = 16;
    internal int CreditCount
    {
        get
        {
            if (Body.Length == 2) return 1;
            if (Body.Length != 4) throw Protocol();
            int count = BinaryPrimitives.ReadUInt16LittleEndian(Body.AsSpan(2));
            return count is >= 2 and <= MaxStreamCredit ? count : throw Protocol();
        }
    }

    internal static PeerFrame Credit(byte origin, long id, ushort stream, int count)
    {
        var body = new byte[count == 1 ? 2 : 4];
        BinaryPrimitives.WriteUInt16LittleEndian(body, stream);
        if (count != 1) BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2), checked((ushort)count));
        return new(PeerOp.Credit, origin, id, body);
    }

    internal int BodySize => checked(Body.Length + (Tail?.Length ?? 0));
    internal int Size => checked(BodySize + 16);
    internal int Lane => Kind switch
    {
        PeerOp.Response or PeerOp.BindAck => 1,
        PeerOp.Request => 2,
        PeerOp.Item or PeerOp.End => 3,
        _ => 0
    };

    internal void Write(IBufferWriter<byte> output)
    {
        WritePrefix(output);
        if (Tail != null) output.Write(Tail.Bytes.Span);
    }

    internal void WritePrefix(IBufferWriter<byte> output)
    {
        var header = output.GetSpan(16);
        header[0] = 0x8B;
        header[1] = (byte)Kind;
        header[2] = Origin;
        header[3] = (byte)Lane;
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], BodySize);
        BinaryPrimitives.WriteInt64LittleEndian(header[8..], Id);
        output.Advance(16);
        output.Write(Body);
    }

    internal async ValueTask FlushAsync(PipeWriter writer, CancellationToken token)
    {
        Write(writer);
        var result = await writer.FlushAsync(token).ConfigureAwait(false);
        if (result.IsCanceled || result.IsCompleted) throw new EndOfStreamException();
    }

    // Consume each fragment as we copy it. Waiting for a whole body to be
    // buffered can deadlock transports whose pause threshold is below MaxPayload.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<PeerFrame> ReadAsync(PipeReader reader, int maximum, CancellationToken token,
        IRpcBufferWriterPool? pool = null)
    {
        var first = await reader.ReadAsync(token).ConfigureAwait(false);
        var data = first.Buffer;
        if (first.IsCanceled || data.IsEmpty && first.IsCompleted)
        {
            reader.AdvanceTo(data.Start);
            throw new EndOfStreamException();
        }

        PeerFrame frame;
        int copied = 0, length;
        if (data.Length < 16)
        {
            var header = new byte[16];
            data.CopyTo(header);
            var received = (int)data.Length;
            reader.AdvanceTo(data.End);
            await FillAsync(reader, header.AsMemory(received), token).ConfigureAwait(false);
            frame = ParseHeader(header, maximum, pool != null, out length);
        }
        else
        {
            // One read and one AdvanceTo for a complete buffered frame. Keep
            // no pipe memory across a continuation or a dispatch.
            var consumed = data.GetPosition(16);
            try
            {
                frame = ParseHeader(data, maximum, pool != null, out length);
                copied = (int)Math.Min(data.Length - 16, frame.Body.Length);
                var fragment = data.Slice(consumed, copied);
                fragment.CopyTo(frame.Body);
                consumed = fragment.End;
            }
            finally { reader.AdvanceTo(consumed); }
        }
        // Controls and stream items can be cached, queued or relayed with
        // lifetimes unrelated to one dispatch. Only the active request and
        // response paths explicitly transfer a large read lease.
        if (length != frame.Body.Length)
            return await ReadLeasedAsync(reader, pool!, frame, length, token).ConfigureAwait(false);
        if (copied != frame.Body.Length)
            await FillAsync(reader, frame.Body.AsMemory(copied), token).ConfigureAwait(false);
        // A malformed grant is invalid even if its call has already retired.
        if (frame.Kind == PeerOp.Credit) _ = frame.CreditCount;
        return frame;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<PeerFrame> ReadLeasedAsync(PipeReader reader, IRpcBufferWriterPool pool, PeerFrame frame,
        int length, CancellationToken token)
    {
        var buffer = pool.Rent(length);
        try
        {
            await FillAsync(reader, buffer.GetMemory(length)[..length], token).ConfigureAwait(false);
            buffer.Advance(length);
            return frame with { Tail = new PeerPayload(pool, buffer) };
        }
        catch
        {
            pool.Return(buffer);
            throw;
        }
    }

    private static PeerFrame ParseHeader(in ReadOnlySequence<byte> data, int maximum, bool allowLease, out int length)
    {
        if (data.FirstSpan.Length >= 16) return ParseHeader(data.FirstSpan, maximum, allowLease, out length);
        Span<byte> header = stackalloc byte[16];
        data.Slice(0, 16).CopyTo(header);
        return ParseHeader(header, maximum, allowLease, out length);
    }

    private static PeerFrame ParseHeader(ReadOnlySpan<byte> header, int maximum, bool allowLease, out int length)
    {
        var kind = (PeerOp)header[1];
        var bodySize = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        var id = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
        if (header[0] != 0x8B || !Enum.IsDefined(kind) || header[2] > 1 ||
            header[3] != new PeerFrame(kind, header[2], id, []).Lane ||
            bodySize < 0 || bodySize > maximum || id < 0 ||
            id == 0 && kind is PeerOp.Request or PeerOp.Response or PeerOp.Cancel or PeerOp.Item or PeerOp.End
                or PeerOp.Credit or PeerOp.Bind or PeerOp.BindAck or PeerOp.Ping or PeerOp.Pong ||
            kind is PeerOp.Hello or PeerOp.Ack && (bodySize is < 26 or > 65536 || id != 0 || header[2] != 0) ||
            kind is PeerOp.GoAway or PeerOp.Drained or PeerOp.Release or PeerOp.Invalidate && id != 0 ||
            kind is PeerOp.GoAway or PeerOp.Invalidate && bodySize != 8 ||
            kind == PeerOp.Release && (bodySize == 0 || bodySize % 8 != 0) ||
            kind == PeerOp.Bind && bodySize < 44 ||
            kind is PeerOp.Request or PeerOp.Response or PeerOp.BindAck && bodySize < 8 ||
            kind == PeerOp.Item && bodySize < 2 ||
            kind == PeerOp.Control && bodySize < 6 ||
            kind is PeerOp.Cancel or PeerOp.Drained && bodySize != 0 ||
            kind == PeerOp.Credit && bodySize is not (2 or 4) ||
            kind == PeerOp.End && bodySize != 2)
            throw Protocol();
        length = bodySize;
        bool lease = allowLease && bodySize >= PeerPayload.Threshold && kind is PeerOp.Request or PeerOp.Response;
        return new(kind, header[2], id, lease || bodySize == 0 ? [] : GC.AllocateUninitializedArray<byte>(bodySize));
    }

    private static async ValueTask FillAsync(PipeReader reader, Memory<byte> target, CancellationToken token)
    {
        while (target.Length > 0)
        {
            var read = await reader.ReadAsync(token).ConfigureAwait(false);
            var take = (int)Math.Min(read.Buffer.Length, target.Length);
            var part = read.Buffer.Slice(0, take);
            part.CopyTo(target.Span);
            reader.AdvanceTo(part.End);
            if (read.IsCanceled || take == 0 && read.IsCompleted) throw new EndOfStreamException();
            target = target[take..];
        }
    }

    internal static SharpLinkException Protocol() => new(SharpLinkErrorCode.ProtocolViolation, "Invalid Protocol v4 frame.");

    internal static byte[] Encode(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        write(writer);
        return stream.ToArray();
    }

    internal static BinaryReader Decode(byte[] body) => new(new MemoryStream(body, false), Encoding.UTF8);
    internal static BinaryReader Decode(ReadOnlyMemory<byte> body)
    {
        if (!System.Runtime.InteropServices.MemoryMarshal.TryGetArray(body, out var segment))
            return Decode(body.ToArray());
        return new(new MemoryStream(segment.Array!, segment.Offset, segment.Count, false), Encoding.UTF8);
    }

    internal static void Finish(BinaryReader reader)
    {
        if (reader.BaseStream.Position != reader.BaseStream.Length) throw Protocol();
    }

    internal static void WriteMetadata(BinaryWriter writer, SharpLinkMetadata? metadata)
    {
        if (metadata is { Count: > 128 }) throw new ArgumentException("Too many metadata entries.");
        writer.Write((ushort)(metadata?.Count ?? 0));
        if (metadata == null) return;
        foreach (var (key, value) in metadata)
        {
            writer.Write(key);
            writer.Write(value);
        }
    }

    internal static SharpLinkMetadata? ReadMetadata(BinaryReader reader, int count)
    {
        if (count == 0) return null;
        if (count > 128) throw Protocol();
        var entries = new KeyValuePair<string, string>[count];
        for (int i = 0; i < count; ++i) entries[i] = new(reader.ReadString(), reader.ReadString());
        return new(entries);
    }

    // This marker is emitted only by the admission boundary of this hop.
    // Never infer permission to retry from an application's error details.
    internal static byte[] AdmissionResult(Exception error)
        => error is SharpLinkException
        {
            Code: SharpLinkErrorCode.ResourceExhausted,
            DetailCode: >= SharpLinkErrorDetails.ResourceExhausted.ServerCallCapacity and
                <= SharpLinkErrorDetails.ResourceExhausted.AdmissionOther
        } ? Result(error, new byte[] { 1 }) : Result(error);

    internal static bool IsAdmissionRefusal(ReadOnlySpan<byte> reply)
        => reply.Length == 9 && reply[8] == 1 &&
            BinaryPrimitives.ReadInt32LittleEndian(reply) == (int)SharpLinkErrorCode.ResourceExhausted &&
            BinaryPrimitives.ReadUInt16LittleEndian(reply[4..]) is
                >= SharpLinkErrorDetails.ResourceExhausted.ServerCallCapacity and
                <= SharpLinkErrorDetails.ResourceExhausted.AdmissionOther &&
            BinaryPrimitives.ReadUInt16LittleEndian(reply[6..]) == 0;

    internal static byte[] Result(Exception? failure, ReadOnlyMemory<byte> payload = default, SharpLinkMetadata? metadata = null)
    {
        if (failure == null && metadata is not { Count: > 0 })
        {
            var result = GC.AllocateUninitializedArray<byte>(checked(payload.Length + 8));
            result.AsSpan(0, 8).Clear();
            payload.Span.CopyTo(result.AsSpan(8));
            return result;
        }
        return EncodeResult(failure, payload, metadata);
    }

    private static byte[] EncodeResult(Exception? failure, ReadOnlyMemory<byte> payload, SharpLinkMetadata? metadata)
    {
        return Encode(writer =>
        {
            var status = failure switch
            {
                null => SharpLinkErrorCode.Unknown,
                SharpLinkException error => error.Code,
                OperationCanceledException => SharpLinkErrorCode.Cancelled,
                _ => SharpLinkErrorCode.RemoteError
            };
            writer.Write((int)status);
            writer.Write((failure as SharpLinkException)?.DetailCode ?? 0);
            WriteMetadata(writer, metadata);
            writer.Write(payload.Span);
        });
    }

    internal static ReadOnlyMemory<byte> ReadResult(ReadOnlyMemory<byte> result, out SharpLinkMetadata? metadata,
        SharpLinkInvocationObservation? observation = null, bool trailers = false)
    {
        if (result.Length >= 8 && BinaryPrimitives.ReadUInt64LittleEndian(result.Span) == 0)
        {
            metadata = null;
            if (trailers) observation?.RecordTrailers(null);
            else observation?.RecordHeaders(null);
            return result[8..];
        }
        using var reader = Decode(result);
        var status = (SharpLinkErrorCode)reader.ReadInt32();
        var detail = reader.ReadUInt16();
        metadata = ReadMetadata(reader, reader.ReadUInt16());
        if (!Enum.IsDefined(status)) throw Protocol();
        // Headers and trailers belong to the received terminal, including
        // well-formed application failures observed by outbound interceptors.
        if (trailers) observation?.RecordTrailers(metadata);
        else observation?.RecordHeaders(metadata);
        if (status != default) throw new SharpLinkException(status, detail, $"Peer returned {status}.");
        return result[(int)reader.BaseStream.Position..];
    }
}

public sealed partial class PeerSession
{
    /// <summary>True when either endpoint requires portable wire schema proof.</summary>
    public bool PortableOnly { get; private set; }

    internal static async Task<PeerSession> NegotiateAsync(SharpLinkNode node, NodeEndpoint endpoint,
        ITransportConnection connection, bool dialer, CancellationToken token)
    {
        var limits = node.Limits;
        var payload = endpoint.Credentials == null ? ReadOnlyMemory<byte>.Empty :
            await endpoint.Credentials.CreatePayloadAsync(token).ConfigureAwait(false);
        if (payload.Length > 65504) throw PeerFrame.Protocol();
        var providers = node.RuntimeContext.Compression.ProviderBindings;
        var advertised = PeerFrame.Encode(w =>
        {
            foreach (var provider in providers) w.Write(provider.WireProfile);
        });
        var hello = PeerFrame.Encode(w =>
        {
            w.Write(SharpLinkGeneratedManifestVersions.ProtocolMinor);
            w.Write(endpoint.Approve == null ? 3UL : 7UL);
            w.Write(endpoint.Portable ? 3UL : 1UL);
            w.Write(limits.MaxPayloadBytes);
            w.Write(limits.ReceiveBytes);
            w.Write((ushort)1);
            w.Write(payload.Length);
            w.Write(payload.Span);
            if (endpoint.OutboundOnly)
            {
                w.Write((ushort)3);
                w.Write(1);
                w.Write((byte)1);
            }
            if (advertised.Length != 0)
            {
                w.Write((ushort)2);
                w.Write(advertised.Length);
                w.Write(advertised);
            }
        });
        if (hello.Length > 65536) throw PeerFrame.Protocol();
        var greeting = new PeerFrame(dialer ? PeerOp.Hello : PeerOp.Ack, 0, 0, hello);
        if (dialer) await greeting.FlushAsync(connection.Output, token).ConfigureAwait(false);
        var remote = await PeerFrame.ReadAsync(connection.Input, 65536, token).ConfigureAwait(false);
        CheckRejection(remote);
        if (remote.Kind != (dialer ? PeerOp.Ack : PeerOp.Hello) || remote.Id != 0 || remote.Origin != 0)
            throw PeerFrame.Protocol();
        using var reader = PeerFrame.Decode(remote.Body);
        var minor = reader.ReadUInt16();
        var supported = reader.ReadUInt64();
        var required = reader.ReadUInt64();
        if (minor < SharpLinkGeneratedManifestVersions.MinimumCompatibleMinor ||
            minor > SharpLinkGeneratedManifestVersions.ProtocolMinor ||
            (supported & 1) == 0 || (required & ~3UL) != 0 || (required & ~supported) != 0 ||
            endpoint.Portable && (supported & 2) == 0)
            throw PeerFrame.Protocol();
        var size = reader.ReadInt32();
        var receive = reader.ReadInt32();
        if (size < 256 || receive < size) throw PeerFrame.Protocol();
        byte[]? credentials = null;
        HashSet<string>? profiles = null;
        var canInvoke = true;
        var seen = new HashSet<ushort>();
        while (reader.BaseStream.Position < remote.Body.Length)
        {
            var type = reader.ReadUInt16();
            var length = reader.ReadInt32();
            if (!seen.Add(type) || length < 0 || length > remote.Body.Length - reader.BaseStream.Position)
                throw PeerFrame.Protocol();
            if (type == 1) credentials = reader.ReadBytes(length);
            else if (type == 2) profiles = ReadProfiles(reader.ReadBytes(length));
            else if (type == 3)
            {
                if (length != 1 || reader.ReadByte() != 1) throw PeerFrame.Protocol();
                canInvoke = false;
            }
            else if ((type & 0x8000) != 0) throw PeerFrame.Protocol();
            else reader.BaseStream.Position += length;
        }
        var origin = (byte)(dialer ? 0 : 1);
        SharpLinkAuthenticationContext? identity = null;
        if (endpoint.Verifier != null)
        {
            var auth = await endpoint.Verifier.AuthenticateAsync(new(connection.Id, credentials ?? [],
                connection.LocalEndPoint, connection.RemoteEndPoint), token).ConfigureAwait(false);
            if (!auth.IsAuthenticated || auth.Context == null || auth.Context.IsExpiredOn(node.Clock))
            {
                var rejected = new SharpLinkException(SharpLinkErrorCode.AuthenticationRejected, "Peer authentication failed.");
                var error = new PeerFrame(PeerOp.Control, origin, 0, Envelope(4, PeerFrame.Result(rejected)));
                await error.FlushAsync(connection.Output, token).ConfigureAwait(false);
                throw rejected;
            }
            identity = auth.Context;
        }
        if (!dialer) await greeting.FlushAsync(connection.Output, token).ConfigureAwait(false);
        var peer = new PeerSession(node, connection, endpoint.Name, identity, origin, Math.Min(size, limits.MaxPayloadBytes))
        {
            PortableOnly = endpoint.Portable || (required & 2) != 0,
            CanInvoke = canInvoke,
            _inbound = endpoint.OutboundOnly ? null : new(),
            _approve = endpoint.Approve,
            _canCoordinate = identity != null && (supported & 4) != 0
        };
        // The dialer takes the first turn. A BindAck failure aborts on both
        // sides before either endpoint can publish a partially prepared session.
        if (!dialer) await peer.AcceptRequiredAsync(token).ConfigureAwait(false);
        await peer.BindRequiredAsync(endpoint.RequiredContracts, token).ConfigureAwait(false);
        if (dialer) await peer.AcceptRequiredAsync(token).ConfigureAwait(false);
        if (profiles != null)
        {
            foreach (var match in providers.OrderBy(p => p.WireProfile, StringComparer.Ordinal))
            {
                if (!profiles.Contains(match.WireProfile)) continue;
                peer._compression = match;
                break;
            }
        }
        return peer;
    }

    private static void CheckRejection(PeerFrame frame)
    {
        if (frame is { Kind: PeerOp.Control, Id: 0 } && frame.Body is [4, 0, 8, 0, 0, 0, ..] && frame.Body.Length == 14)
            throw new SharpLinkException(SharpLinkErrorCode.AuthenticationRejected, "Peer authentication failed.");
    }

    private async Task BindRequiredAsync(Type[]? required, CancellationToken token)
    {
        if (!CanInvoke && required is { Length: > 0 })
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "The peer disabled a required direction.");
        await CheckPeerInventoryAsync(token).ConfigureAwait(false);
        foreach (var type in required ?? [])
        {
            var (contract, _) = _node.ResolveContract(type);
            var view = new ContractView(contract.ContractId, default, contract.Methods);
            var request = new PeerFrame(PeerOp.Bind, _origin, ++_transaction, view.Encode());
            if (request.Body.Length > _maxPayload) throw PeerFrame.Protocol();
            await request.FlushAsync(_transport.Output, token).ConfigureAwait(false);
            var reply = await PeerFrame.ReadAsync(_transport.Input, _maxPayload, token).ConfigureAwait(false);
            CheckRejection(reply);
            if (reply.Kind != PeerOp.BindAck || reply.Id != request.Id || reply.Origin != _origin)
                throw PeerFrame.Protocol();
            var routes = new BoundRoutes(this, []);
            ReadBinding(view, PeerFrame.ReadResult(reply.Body, out _).ToArray(), routes);
            routes.RequireAll(view);
            _prepared.Add((view.Id, Convert.ToBase64String(request.Body)), (routes, Task.FromResult(routes)));
        }
        _node.CheckReady(this, token, publishing: false);
        var ready = new PeerFrame(PeerOp.Control, _origin, 0, Envelope(3, []));
        await ready.FlushAsync(_transport.Output, token).ConfigureAwait(false);
    }

    private async Task AcceptRequiredAsync(CancellationToken token)
    {
        long previous = 0;
        while (true)
        {
            var frame = await PeerFrame.ReadAsync(_transport.Input, _maxPayload, token).ConfigureAwait(false);
            CheckRejection(frame);
            if (frame.Origin != Remote) throw PeerFrame.Protocol();
            if (frame is { Kind: PeerOp.Control, Id: 0 } && frame.Body is [3, 0, 0, 0, 0, 0]) return;
            if (previous == 0 && frame is { Kind: PeerOp.Control, Id: 0 } && frame.Body is [13, 0, ..])
            {
                await ConfirmInventoryAsync(frame, token).ConfigureAwait(false);
                continue;
            }
            if (frame.Kind != PeerOp.Bind || frame.Id <= previous) throw PeerFrame.Protocol();
            previous = frame.Id;
            var reply = CreateBindingResponse(frame, negotiating: true);
            if (reply.Body.Length > _maxPayload) throw PeerFrame.Protocol();
            await reply.FlushAsync(_transport.Output, token).ConfigureAwait(false);
            PeerFrame.ReadResult(reply.Body, out _);
        }
    }
}
