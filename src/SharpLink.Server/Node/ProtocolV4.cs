using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;

namespace SharpLink;

internal enum PeerOp : byte
{
    Hello, Ack, Bind, BindAck, Request, Response, Cancel, Item, End, Credit,
    GoAway, Drained, Release, Invalidate, Ping, Pong, Control
}

internal readonly record struct PeerFrame(PeerOp Kind, byte Origin, long Id, byte[] Body)
{
    internal int Size => Body.Length + 16;
    internal int Lane => Kind switch
    {
        PeerOp.Response or PeerOp.BindAck => 1,
        PeerOp.Request => 2,
        PeerOp.Item or PeerOp.End => 3,
        _ => 0
    };

    internal void Write(IBufferWriter<byte> output)
    {
        var header = output.GetSpan(16);
        header[0] = 0x8B;
        header[1] = (byte)Kind;
        header[2] = Origin;
        header[3] = (byte)Lane;
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], Body.Length);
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
    internal static async ValueTask<PeerFrame> ReadAsync(PipeReader reader, int maximum, CancellationToken token)
    {
        var header = new byte[16];
        await FillAsync(reader, header, token).ConfigureAwait(false);
        var kind = (PeerOp)header[1];
        var bodySize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        var id = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
        if (header[0] != 0x8B || !Enum.IsDefined(kind) || header[2] > 1 ||
            header[3] != new PeerFrame(kind, header[2], id, []).Lane ||
            bodySize < 0 || bodySize > maximum || id < 0 ||
            id == 0 && kind is PeerOp.Request or PeerOp.Response or PeerOp.Cancel or PeerOp.Item or PeerOp.End
                or PeerOp.Credit or PeerOp.Bind or PeerOp.BindAck ||
            kind is PeerOp.Hello or PeerOp.Ack && bodySize > 65536 ||
            kind == PeerOp.GoAway && bodySize != 8 ||
            kind is PeerOp.Cancel or PeerOp.Drained && bodySize != 0 ||
            kind is PeerOp.Credit or PeerOp.End && bodySize != 2)
            throw Protocol();
        var body = new byte[bodySize];
        await FillAsync(reader, body, token).ConfigureAwait(false);
        return new(kind, header[2], id, body);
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

    internal static SharpLinkMetadata? ReadMetadata(BinaryReader reader)
    {
        int count = reader.ReadUInt16();
        if (count == 0) return null;
        if (count > 128) throw Protocol();
        var entries = new KeyValuePair<string, string>[count];
        for (int i = 0; i < count; ++i) entries[i] = new(reader.ReadString(), reader.ReadString());
        return new(entries);
    }

    internal static byte[] Result(Exception? failure, ReadOnlyMemory<byte> payload = default, SharpLinkMetadata? metadata = null)
        => Encode(writer =>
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

    internal static ReadOnlyMemory<byte> ReadResult(byte[] result, out SharpLinkMetadata? metadata)
    {
        using var reader = Decode(result);
        var status = (SharpLinkErrorCode)reader.ReadInt32();
        var detail = reader.ReadUInt16();
        metadata = ReadMetadata(reader);
        if (!Enum.IsDefined(status)) throw Protocol();
        if (status != default) throw new SharpLinkException(status, detail, $"Peer returned {status}.");
        return result.AsMemory((int)reader.BaseStream.Position);
    }
}

public sealed partial class PeerSession
{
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
            w.Write(1UL);
            w.Write(1UL);
            w.Write(limits.MaxPayloadBytes);
            w.Write(limits.ReceiveBytes);
            w.Write((ushort)1);
            w.Write(payload.Length);
            w.Write(payload.Span);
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
        if (remote.Kind != (dialer ? PeerOp.Ack : PeerOp.Hello) || remote.Id != 0 || remote.Origin != 0)
            throw PeerFrame.Protocol();
        using var reader = PeerFrame.Decode(remote.Body);
        var minor = reader.ReadUInt16();
        if (minor < SharpLinkGeneratedManifestVersions.MinimumCompatibleMinor ||
            minor > SharpLinkGeneratedManifestVersions.ProtocolMinor ||
            (reader.ReadUInt64() & 1) == 0 || (reader.ReadUInt64() & ~1UL) != 0)
            throw PeerFrame.Protocol();
        var size = reader.ReadInt32();
        var receive = reader.ReadInt32();
        if (size < 256 || receive < size) throw PeerFrame.Protocol();
        byte[]? credentials = null;
        HashSet<string>? profiles = null;
        var seen = new HashSet<ushort>();
        while (reader.BaseStream.Position < remote.Body.Length)
        {
            var type = reader.ReadUInt16();
            var length = reader.ReadInt32();
            if (!seen.Add(type) || length < 0 || length > remote.Body.Length - reader.BaseStream.Position)
                throw PeerFrame.Protocol();
            if (type == 1) credentials = reader.ReadBytes(length);
            else if (type == 2) profiles = ReadProfiles(reader.ReadBytes(length));
            else if ((type & 0x8000) != 0) throw PeerFrame.Protocol();
            else reader.BaseStream.Position += length;
        }
        SharpLinkAuthenticationContext? identity = null;
        if (endpoint.Verifier != null)
        {
            var auth = await endpoint.Verifier.AuthenticateAsync(new(connection.Id, credentials ?? [],
                connection.LocalEndPoint, connection.RemoteEndPoint), token).ConfigureAwait(false);
            if (!auth.IsAuthenticated || auth.Context == null || auth.Context.IsExpiredOn(node.Clock))
                throw new SharpLinkException(SharpLinkErrorCode.AuthenticationRejected, "Peer authentication failed.");
            identity = auth.Context;
        }
        if (!dialer) await greeting.FlushAsync(connection.Output, token).ConfigureAwait(false);
        var origin = (byte)(dialer ? 0 : 1);
        var ready = new PeerFrame(PeerOp.Control, origin, 0, [3, 0, 0, 0, 0, 0]);
        if (dialer) await ready.FlushAsync(connection.Output, token).ConfigureAwait(false);
        var confirmed = await PeerFrame.ReadAsync(connection.Input, 6, token).ConfigureAwait(false);
        if (confirmed.Kind != PeerOp.Control || confirmed.Id != 0 || confirmed.Origin == origin ||
            !confirmed.Body.AsSpan().SequenceEqual(ready.Body)) throw PeerFrame.Protocol();
        if (!dialer) await ready.FlushAsync(connection.Output, token).ConfigureAwait(false);
        var peer = new PeerSession(node, connection, endpoint.Name, identity, origin, Math.Min(size, limits.MaxPayloadBytes));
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
}
