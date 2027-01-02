using System.IO.Pipelines;
using System.Text;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Only generated contract identities and actual transport buffers cross this boundary.
    // This peer deliberately has its own header, payload, result and compression codecs.
    private sealed class WireBody(byte[] bytes)
    {
        private int _offset;
        internal int Remaining => bytes.Length - _offset;

        internal ReadOnlySpan<byte> Take(int count)
        {
            Check((uint)count <= (uint)Remaining, $"Truncated body at {_offset}, need {count} of {Remaining}.");
            _offset += count;
            return bytes.AsSpan(_offset - count, count);
        }

        internal byte Byte() => Take(1)[0];
        internal ushort Short() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        internal int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long Long() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

        private string Text()
        {
            var size = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                byte next = Byte();
                Check(shift < 28 || next < 8, "Invalid UTF-8 byte length.");
                size |= (next & 127) << shift;
                if (next < 128) return new UTF8Encoding(false, true).GetString(Take(size));
            }
            throw new InvalidDataException();
        }

        internal void Request(long route, string? tag = null)
        {
            Check(Long() == route && Long() is > 0 and <= 300_000_000, "Wrong grant or remaining deadline ticks.");
            Check(Short() == (tag == null ? 0 : 1), "Wrong request metadata count.");
            if (tag != null) Check(Text() == "tag" && Text() == tag, "Request metadata lost its UTF-8 contents.");
        }

        internal void Success()
            => Check(Int() == 0 && Short() == 0 && Short() == 0, "Expected success without detail or metadata.");

        internal void End(byte[] expected)
        {
            var actual = Take(Remaining);
            Check(actual.SequenceEqual(expected),
                $"Expected {Convert.ToHexString(expected)}, got {Convert.ToHexString(actual)}.");
        }

        internal byte[] Expand()
        {
            Check(Byte() == 1, "Request was not compressed.");
            int size = Int();
            Check(size is > 0 and <= 1048576 && Take(4).SequenceEqual("TLR1"u8), "Bad RLE prefix.");
            var output = new byte[size];
            int written = 0;
            while (Remaining > 4)
            {
                int run = Byte();
                Check(run > 0 && run <= size - written, "Invalid RLE run length.");
                output.AsSpan(written, run).Fill(Byte());
                written += run;
            }
            uint checksum = 2166136261;
            foreach (byte value in output) checksum = unchecked((checksum ^ value) * 16777619);
            Check(written == size && BinaryPrimitives.ReadUInt32LittleEndian(Take(4)) == checksum, "Bad RLE trailer.");
            End([]);
            return output;
        }
    }

    private sealed class WirePeer(ITransportConnection connection, CancellationToken token)
    {
        private static readonly byte[] Lanes = [0, 0, 0, 1, 2, 1, 0, 3, 3, 0, 0, 0, 0, 0, 0, 0, 0];
        private readonly Stream _input = connection.Input.AsStream(leaveOpen: true);

        internal async Task<WireBody> ReadAsync(byte kind, byte origin, long id)
        {
            var header = new byte[16];
            await _input.ReadExactlyAsync(header, token);
            Check(header[0] == 0x8B && header[1] == kind && header[2] == origin && header[3] == Lanes[kind] &&
                BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8)) == id,
                $"Expected opcode {kind}, origin {origin}, id {id}, got {Convert.ToHexString(header)}.");
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            Check(length <= (kind < 2 ? 65536 : 1048576), "Overlong frame.");
            var body = new byte[length];
            await _input.ReadExactlyAsync(body, token);
            return new(body);
        }

        internal async Task WriteAsync(byte kind, byte origin, long id, byte[] body, bool fragment = false)
        {
            byte[] bytes = [0x8B, kind, origin, Lanes[kind], .. I32(body.Length), .. I64(id), .. body];
            if (!fragment) await connection.Output.WriteAsync(bytes, token);
            else
                for (int i = 0; i < bytes.Length; i++)
                    await connection.Output.WriteAsync(bytes.AsMemory(i, 1), token);
        }

        internal Task QueryAsync(byte origin, long id, byte operation, byte[] body)
            => WriteAsync(16, origin, id, [operation, 0, .. I32(body.Length), .. body]);

        internal async Task<WireBody> ReplyAsync(byte origin, long id, ushort operation)
        {
            var reply = await ReadAsync(16, origin, id);
            Check(reply.Short() == operation && reply.Int() == reply.Remaining, "Bad control reply envelope.");
            reply.Success();
            return reply;
        }

        internal async Task GrantAsync(byte origin, long transaction, SharpLinkGeneratedContractDescriptor contract,
            long firstRoute, byte[]? selector = null)
        {
            var request = await ReadAsync(2, origin, transaction);
            Check(request.Long() == contract.ContractId && request.Long() == 0 && request.Long() == 0 &&
                request.Int() == contract.Methods.Count, "Incorrect generated contract view.");
            var reply = new List<byte>(new byte[8]);
            foreach (var method in contract.Methods)
            {
                Check(request.Long() == method.MethodId && request.Long() == unchecked((long)method.SignatureHash),
                    $"Unexpected method or signature for {method.Name}.");
                reply.AddRange(MethodBytes(method));
                reply.AddRange(I64(firstRoute++));
            }
            request.End(selector ?? []);
            await WriteAsync(3, origin, transaction, reply.ToArray());
        }
    }

    private static byte[] I32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] I64(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] MethodBytes(SharpLinkGeneratedMethodDescriptor method)
        => [.. I64(method.MethodId), .. I64(unchecked((long)method.SignatureHash))];

    private static byte[] WireView(long contract, params SharpLinkGeneratedMethodDescriptor[] methods)
        => [.. I64(contract), .. new byte[16], .. I32(methods.Length), .. methods.SelectMany(MethodBytes)];

    private static byte[] WireHello(byte supported)
        => [0, 0, .. I64(supported), .. I64(1), .. I32(1048576), .. I32(4194304)];

    private static byte[] WireRequest(long route, byte[] argument)
        => [.. I64(route), .. I64(100_000_000), 0, 0, 0, .. argument];

    [Test]
    [Arguments("tcp", true)]
    [Arguments("tcp", false)]
    [Arguments("pipe", true)]
    [Arguments("pipe", false)]
    [Arguments("shared", true)]
    [Arguments("shared", false)]
    public Task IndependentPeerVerifiesDuplexV4PayloadsOnRealTransports(string carrier, bool nodeDialer)
        => CheckDuplexWireAsync(carrier, nodeDialer, requireCoordination: false);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task AuthenticatedPeerMayRequireAdvertisedCoordinationInEitherGreeting(bool nodeDialer)
        => CheckDuplexWireAsync("tcp", nodeDialer, requireCoordination: true);

    private static async Task CheckDuplexWireAsync(string carrier, bool nodeDialer, bool requireCoordination)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var name = "v4-" + Guid.NewGuid().ToString("N");
        await using IServerTransportListener listener = carrier switch
        {
            "tcp" => new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)),
            "pipe" => new NamedPipeServerTransportListener(name),
            "shared" => new SharedMemoryServerTransportListener(name),
            _ => throw new ArgumentOutOfRangeException(nameof(carrier))
        };
        await using IClientTransportFactory factory = carrier switch
        {
            "tcp" => new SocketClientTransportFactory(listener.LocalEndPoint!),
            "pipe" => new NamedPipeClientTransportFactory(name),
            "shared" => new SharedMemoryClientTransportFactory(name),
            _ => throw new ArgumentOutOfRangeException(nameof(carrier))
        };
        var builder = SharpLinkNode.CreateBuilder();
        if (nodeDialer) builder.Dial("wire", () => factory);
        else builder.Listen("wire", _ => ValueTask.FromResult(listener));
        var published = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifier = SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
            request.Payload.Span.SequenceEqual(new byte[] { 0xAA, 0xBB })
                ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", "tenant", ["route"]))
                : SharpLinkAuthenticationResult.Reject()));
        var credentials = SharpLinkAuthenticator.CreateClient(_ =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 0xAA, 0xBB }));
        using var runtime = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.Compression.Providers.Add(new TestCompressionProvider())).Build();
        RpcRollout? approval = null;
        await using var node = builder.UseRuntimeContext(runtime).Authenticate("wire", verifier, credentials)
            .AllowCoordinatedPromotion("wire", (_, offer, _) => ValueTask.FromResult(offer.Revision == 7 ? approval : null))
            .AllowDiscovery("wire").RequireContract<INodeV5Counter>("wire")
            .OnPeerConnected(peer => { published.TrySetResult(peer); return default; }).Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1),
            Expose.On("wire").AllowGenerationSelection("route"), ct);
        approval = await service.StageServiceAsync(new Counter(11), cancellationToken: ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var candidate = approval.GetCandidateGeneration(contract.ContractId);
        // The bound counter is deliberately private. Only the independently
        // discoverable contract from this same generated assembly may be listed.
        await using var visible = await node.CreateServiceAsync<IJsonGateway>(new JsonGateway(), Expose.On("wire"), ct);
        var catalogContract = node.ResolveContract(typeof(IJsonGateway)).Contract;
        await node.StartAsync(ct);
        var opening = nodeDialer ? node.OpenSessionAsync("wire", ct) : published.Task;
        await using var connection = nodeDialer ? await listener.AcceptAsync(ct) : await factory.ConnectAsync(ct);
        var wire = new WirePeer(connection, ct);
        byte local = (byte)(nodeDialer ? 0 : 1);
        byte remote = (byte)(1 - local);
        await ExchangeWireGreetingsAsync(wire, local, remote, contract, published, requireCoordination);
        var peer = await opening.WaitAsync(ct);
        Check(peer.CompressionProfile == "test.rle/v1" && peer.PeerId == "peer" && peer.IsActive,
            "Session was published without its negotiated profile or identity.");
        await CheckWireCallsAsync(wire, local, remote, contract, peer, ct);
        await CheckWireRoutesAsync(wire, local, remote, contract, peer, candidate, ct);
        var hash = await CheckWirePromotionAsync(wire, local, remote, contract, candidate, service.Revision);
        Check(service.GetPrimaryGeneration(contract.ContractId) == candidate, "Commit published a different generation.");
        await CheckWireSchemaAsync(wire, remote, catalogContract, candidate.PublisherEpoch, hash);
        // Refresh and health queries are reserved, with no success payload
        // or negotiated capability. Both must reject with the same operation
        // and transaction number, without displacing the live session.
        await wire.WriteAsync(16, remote, 15, [14, 0, 0, 0, 0, 0], fragment: true);
        (await wire.ReadAsync(16, remote, 15)).End([14, 0, 8, 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0]);
        await wire.WriteAsync(16, remote, 16, [15, 0, 1, 0, 0, 0, 1], fragment: true);
        (await wire.ReadAsync(16, remote, 16)).End([15, 0, 8, 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0]);
        await CheckWireDrainAsync(wire, local, remote, node, peer, ct);
    }

    private static async Task ExchangeWireGreetingsAsync(WirePeer wire, byte local, byte remote,
        SharpLinkGeneratedContractDescriptor contract, TaskCompletionSource<PeerSession> published, bool requireCoordination)
    {
        byte[] greeting = [.. WireHello(7), 1, 0, 2, 0, 0, 0, 0xAA, 0xBB,
            2, 0, 12, 0, 0, 0, 11, .. "test.rle/v1"u8];
        if (local == 0) (await wire.ReadAsync(0, 0, 0)).End(greeting);
        // Only the independent peer requires coordination. The node advertises
        // support in both roles without making the capability mandatory.
        var peerGreeting = greeting.ToArray();
        if (requireCoordination) peerGreeting[10] = 5;
        // Unknown optional extension after the two known singleton fields.
        await wire.WriteAsync(remote, 0, 0, [.. peerGreeting, 0x66, 0, 2, 0, 0, 0, 3, 4], fragment: true);
        if (local == 1) (await wire.ReadAsync(1, 0, 0)).End(greeting);

        byte[] ready = [3, 0, 0, 0, 0, 0];
        for (byte direction = 0; direction < 2; direction++)
        {
            Check(!published.Task.IsCompleted, "Peer became visible before both required bindings.");
            if (direction == local)
            {
                await wire.GrantAsync(local, 1, contract, 0x1000001);
                (await wire.ReadAsync(16, local, 0)).End(ready);
            }
            else
            {
                var add = contract.Methods.Single(m => m.Name == "Add");
                var map = contract.Methods.Single(m => m.Name == "Map");
                await wire.WriteAsync(2, remote, 1, WireView(contract.ContractId, add, map), fragment: true);
                var reply = await wire.ReadAsync(3, remote, 1);
                reply.Success();
                reply.End([.. MethodBytes(add), .. I64(0x1000001), .. MethodBytes(map), .. I64(0x1000002)]);
                Check(!published.Task.IsCompleted, "Missing peer Ready did not block publication.");
                await wire.WriteAsync(16, remote, 0, ready);
            }
        }
    }

    private static async Task CheckWireCallsAsync(WirePeer wire, byte local, byte remote,
        SharpLinkGeneratedContractDescriptor contract, PeerSession peer, CancellationToken ct)
    {
        var tag = new string('a', 130) + "雪";
        var proxy = peer.CreateProxy<INodeV5Counter>(new()
        {
            Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("tag", tag))
        }).Service;
        long add = 0x1000001 + contract.Methods.TakeWhile(m => m.Name != "Add").Count();
        var pending = proxy.Add(40, ct).AsTask();
        var request = await wire.ReadAsync(4, local, 1);
        request.Request(add, tag);
        request.End([0, 40, 0, 0, 0]);

        // One request in each direction and a control transaction share number 1.
        await wire.QueryAsync(remote, 1, 6, [.. I64(1), 0]);
        (await wire.ReplyAsync(remote, 1, 6)).End(I64(1));
        byte[] metadata = [1, 0, 3, .. "tag"u8, 3, 0xE9, 0x9B, 0xAA];
        await wire.WriteAsync(4, remote, 1, [.. I64(0x1000001), .. I64(100_000_000), .. metadata,
            0, 41, 0, 0, 0], fragment: true);
        (await wire.ReadAsync(5, remote, 1)).End([.. new byte[8], 0, 42, 0, 0, 0]);
        Check(!pending.IsCompleted, "Same-number reverse traffic completed a local call.");

        // Compressed Int32(42), one run of 2A, three of 00 and the little-endian FNV-1a checksum.
        await wire.WriteAsync(5, local, 1, [.. new byte[6], .. metadata, 1, 4, 0, 0, 0, .. "TLR1"u8,
            1, 42, 3, 0, 0xDF, 0x4D, 0xD8, 0x72], fragment: true);
        Check(await pending.WaitAsync(ct) == 42, "Compressed response did not match the request.");

        var denied = proxy.Add(1, ct).AsTask();
        request = await wire.ReadAsync(4, local, 2);
        request.Request(add, tag);
        request.End([0, 1, 0, 0, 0]);
        var preference = peer.SetResponseCompressionAsync(true, ct).AsTask();
        (await wire.ReadAsync(16, local, 2)).End([6, 0, 9, 0, 0, 0, .. I64(1), 1]);
        await wire.QueryAsync(local, 2, 6, [.. new byte[8], .. I64(1)]);
        Check(await preference == 1 && !denied.IsCompleted, "Control acknowledgement consumed a business result.");
        await wire.WriteAsync(5, local, 2, [9, 0, 0, 0, 3, 0, .. metadata]);
        await ExpectAsync<SharpLinkException>(() => denied.WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted && e.DetailCode == 3);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = proxy.Add(2, cancel.Token).AsTask();
        request = await wire.ReadAsync(4, local, 3);
        request.Request(add, tag);
        request.End([0, 2, 0, 0, 0]);
        await cancel.CancelAsync();
        (await wire.ReadAsync(6, local, 3)).End([]);
        await ExpectAsync<OperationCanceledException>(() => cancelled.WaitAsync(ct), _ => !ct.IsCancellationRequested);

        // An output success needs End(0) and an empty negotiated envelope.
        // A remote failure after an item may terminate without End(0).
        var count = 0x1000001 + contract.Methods.TakeWhile(m => m.Name != "Count").Count();
        for (int id = 4; id <= 8; ++id)
        {
            await using var reader = proxy.Count(1, ct).GetAsyncEnumerator(ct);
            var next = reader.MoveNextAsync().AsTask();
            request = await wire.ReadAsync(4, local, id);
            request.Request(count, tag);
            request.End([0, 1, 0, 0, 0]);
            (await wire.ReadAsync(9, local, id)).End([0, 0]);
            if (id == 8)
            {
                await wire.WriteAsync(7, local, id, [0, 0, 0, 42, 0, 0, 0]);
                Check(await next.WaitAsync(ct) && reader.Current == 42, "An error discarded the output prefix.");
                next = reader.MoveNextAsync().AsTask();
                (await wire.ReadAsync(9, local, id)).End([0, 0]);
                await wire.WriteAsync(5, local, id, [9, 0, 0, 0, 3, 0, 0, 0]);
                await ExpectAsync<SharpLinkException>(() => next.WaitAsync(ct),
                    e => e.Code == SharpLinkErrorCode.ResourceExhausted && e.DetailCode == 3);
                continue;
            }
            if (id != 4) await wire.WriteAsync(8, local, id, [0, 0]);
            byte[] tail = id switch { 4 => [0], 5 => [], 6 => [2], _ => [0, 41] };
            await wire.WriteAsync(5, local, id, [.. new byte[8], .. tail]);
            await ExpectAsync<SharpLinkException>(() => next.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.ProtocolViolation);
        }

        // Map has input stream 1 and output stream 0. No producer can advance without credit.
        await wire.WriteAsync(4, remote, 2, WireRequest(0x1000002, []));
        await wire.WriteAsync(9, remote, 2, [0, 0]);
        (await wire.ReadAsync(9, remote, 2)).End([1, 0]);
        await wire.WriteAsync(7, remote, 2, [1, 0, 0, 41, 0, 0, 0], fragment: true);
        (await wire.ReadAsync(7, remote, 2)).End([0, 0, 0, 42, 0, 0, 0]);
        await wire.WriteAsync(9, remote, 2, [0, 0]);
        (await wire.ReadAsync(9, remote, 2)).End([1, 0]);
        await wire.WriteAsync(8, remote, 2, [1, 0]);
        (await wire.ReadAsync(8, remote, 2)).End([0, 0]);
        (await wire.ReadAsync(5, remote, 2)).End(new byte[9]);

        await wire.WriteAsync(4, remote, 3, [.. I64(0x1000001), .. I64(0), 0, 0, 0, 1, 0, 0, 0]);
        (await wire.ReadAsync(5, remote, 3)).End([13, 0, 0, 0, 0, 0, 0, 0]);
    }

    private static async Task CheckWireRoutesAsync(WirePeer wire, byte local, byte remote,
        SharpLinkGeneratedContractDescriptor contract, PeerSession peer, RpcGenerationId candidate, CancellationToken ct)
    {
        var method = contract.Methods.Single(m => m.Name == "Add");
        var view = WireView(contract.ContractId, method);
        byte[] exact = [0x47, 1, 1, .. candidate.PublisherEpoch.ToByteArray(),
            .. candidate.RegistrationId.ToByteArray(), .. I64(candidate.Generation)];
        byte[] key = [0x47, 1, 2, 1];
        byte[] tenant = [0x47, 1, 3];
        await wire.WriteAsync(12, remote, 0, I64(0x1000001));
        await wire.WriteAsync(2, remote, 2, [.. view, .. exact]);
        (await wire.ReadAsync(3, remote, 2)).End([.. new byte[8], .. MethodBytes(method), .. I64(0x2000001)]);
        await wire.WriteAsync(12, remote, 0, I64(0x1000001)); // stale release after slot reuse
        await wire.WriteAsync(4, remote, 4, WireRequest(0x1000001, I32(31)));
        (await wire.ReadAsync(5, remote, 4)).End([22, 0, 0, 0, 0, 0, 0, 0]);
        await wire.WriteAsync(4, remote, 5, WireRequest(0x2000001, I32(31)));
        (await wire.ReadAsync(5, remote, 5)).End([.. new byte[8], 0, 42, 0, 0, 0]);

        long transaction = 3;
        foreach (var suffix in new[] { key, tenant })
        {
            long route = 0x1000000 + transaction;
            await wire.WriteAsync(2, remote, transaction, [.. view, .. suffix]);
            (await wire.ReadAsync(3, remote, transaction)).End([.. new byte[8], .. MethodBytes(method), .. I64(route)]);
            await wire.WriteAsync(4, remote, transaction + 3, WireRequest(route, I32(20)));
            (await wire.ReadAsync(5, remote, transaction + 3)).End([.. new byte[8], 0, 21, 0, 0, 0]);
            ++transaction;
        }
        byte[][] invalid = [[0x47, 2, 3], [0x47, 1, 2, 100], [0x47, 1, 3, 0], exact[..^1]];
        foreach (var suffix in invalid)
        {
            await wire.WriteAsync(2, remote, transaction, [.. view, .. suffix]);
            (await wire.ReadAsync(3, remote, transaction++)).End([7, 0, 0, 0, 0, 0, 0, 0]);
        }

        // Compression applies only to a business envelope. A route-only Map
        // has no scalar arguments, but its streams still use the normal framing.
        await wire.WriteAsync(4, remote, 8, I64(0x1000002), fragment: true);
        await wire.WriteAsync(9, remote, 8, [0, 0]);
        (await wire.ReadAsync(9, remote, 8)).End([1, 0]);
        await wire.WriteAsync(8, remote, 8, [1, 0]);
        (await wire.ReadAsync(8, remote, 8)).End([0, 0]);
        (await wire.ReadAsync(5, remote, 8)).End(new byte[9]);

        // Independently check what the generated client puts on the wire, including key bucketing.
        await ReleaseAndCheckAsync(0x1000001);
        await PrepareAsync(3, RpcGenerationSelection.Exact(candidate), exact);
        await PrepareAsync(4, RpcGenerationSelection.ForKey("invoice-1"), key);
        await PrepareAsync(5, RpcGenerationSelection.ForTenant(), tenant);

        async Task PrepareAsync(long id, RpcGenerationSelection selector, byte[] suffix)
        {
            var proxy = peer.CreateRoutedProxy<INodeV5Counter>(selector);
            var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
            long first = (id << 24) + 1;
            await wire.GrantAsync(local, id, contract, first, suffix);
            await preparing;
            await ReleaseAndCheckAsync(first);
        }

        async Task ReleaseAndCheckAsync(long first)
        {
            // A Windows pipe write can require the remote read to complete.
            // Drive both ends and require both the bytes and the physical receipt.
            var receipt = peer.ReleaseBindingsAsync<INodeV5Counter>(ct).AsTask();
            var release = await wire.ReadAsync(12, local, 0);
            var grants = Enumerable.Range(0, contract.Methods.Count).Select(i => first + i).ToHashSet();
            while (release.Remaining > 0) Check(grants.Remove(release.Long()), "Released an unknown or duplicate grant.");
            Check(grants.Count == 0, "A contract release omitted a route.");
            await receipt.WaitAsync(ct);
        }
    }

    private static async Task<byte[]> CheckWirePromotionAsync(WirePeer wire, byte local, byte remote,
        SharpLinkGeneratedContractDescriptor contract, RpcGenerationId candidate, long revision)
    {
        // Prepare, commit and confirm. The reverse probe must bind the exact proposed view and release it.
        var operation = new Guid("00112233-4455-6677-8899-aabbccddeeff").ToByteArray();
        var view = WireView(contract.ContractId, contract.Methods.ToArray());
        byte[] offer = [.. operation, .. Guid.NewGuid().ToByteArray(), .. Guid.NewGuid().ToByteArray(),
            .. I64(7), .. I32(1), .. I64(17), .. I32(view.Length), .. view];
        await wire.QueryAsync(remote, 10, 10, offer);
        var reply = await wire.ReplyAsync(remote, 10, 10);
        var commit = reply.Take(reply.Remaining).ToArray();
        var proposal = new WireBody(commit);
        Check(proposal.Take(16).SequenceEqual(operation) && new Guid(proposal.Take(16)) == candidate.PublisherEpoch &&
            new Guid(proposal.Take(16)) == candidate.RegistrationId && proposal.Long() == revision &&
            proposal.Int() == 1 && proposal.Long() == candidate.Generation && proposal.Int() == view.Length &&
            proposal.Long() == contract.ContractId, "Incorrect promotion offer identity.");
        var hash = proposal.Take(16).ToArray();
        Check(hash.Any(b => b != 0), "Missing promotion assembly hash.");
        proposal.End(view[24..]);
        // Both generations have identical method and owner hashes. Echoing the
        // approved view before commit must not allocate a route to the old primary.
        await wire.WriteAsync(2, remote, 9, [.. I64(contract.ContractId), .. hash, .. view[24..]]);
        (await wire.ReadAsync(3, remote, 9)).End([10, 0, 0, 0, 0, 0, 0, 0]);
        await wire.QueryAsync(remote, 11, 11, commit);
        (await wire.ReadAsync(13, remote, 0)).End(I64(contract.ContractId));
        await wire.GrantAsync(local, 6, contract, 0x6000001);
        var release = await wire.ReadAsync(12, local, 0);
        for (int i = 0; i < contract.Methods.Count; i++)
            Check(release.Long() == 0x6000001 + i, "Promotion released an unrelated route.");
        release.End([]);
        (await wire.ReplyAsync(remote, 11, 11)).End([]);
        await wire.QueryAsync(remote, 12, 12, operation);
        (await wire.ReplyAsync(remote, 12, 12)).End([]);
        return hash;
    }

    private static async Task CheckWireSchemaAsync(WirePeer wire, byte remote,
        SharpLinkGeneratedContractDescriptor contract, Guid epoch, byte[] hash)
    {
        const long schema = 0x01304D4843534C53;
        long? revision = null;
        for (byte op = 8; op <= 9; op++)
        {
            await wire.QueryAsync(remote, op + 5, op, [.. I64(schema), .. I64(op == 8 ? 0 : contract.ContractId)]);
            var reply = await wire.ReplyAsync(remote, op + 5, op);
            Check(new Guid(reply.Take(16)) == epoch, "Unexpected catalog publisher.");
            var version = reply.Long();
            revision ??= version;
            Check(version > 0 && version == revision && reply.Long() == schema && reply.Int() == 0 &&
                reply.Int() == 1, "Unexpected catalog version, status or entry count.");
            var documentBytes = reply.Int();
            Check(op == 8 ? documentBytes == 0 : documentBytes > 0, "Wrong schema document size.");
            Check(reply.Long() == contract.ContractId && reply.Take(16).SequenceEqual(hash), "Wrong schema owner.");
            int nameBytes = reply.Int();
            Check(Encoding.UTF8.GetString(reply.Take(nameBytes)) == contract.ContractName, "Wrong catalog name.");
            _ = reply.Take(documentBytes);
            reply.End(new byte[(8 - (28 + nameBytes + documentBytes) % 8) % 8]);
        }
    }

    private static async Task CheckWireDrainAsync(WirePeer wire, byte local, byte remote, SharpLinkNode node,
        PeerSession peer, CancellationToken ct)
    {
        var contract = node.ResolveContract(typeof(ICompressionService)).Contract;
        byte[] data = Enumerable.Repeat((byte)42, 8192).ToArray();
        var echo = peer.GetProxy<ICompressionService>().EchoBytesAsync(data).AsTask();
        await wire.GrantAsync(local, 7, contract, 0x7000001);
        var request = await wire.ReadAsync(4, local, 9);
        request.Request(0x7000001 + contract.Methods.TakeWhile(m => m.Name != "EchoBytesAsync").Count());
        var expanded = request.Expand();
        Check(BinaryPrimitives.ReadInt32LittleEndian(expanded) == expanded.Length - 4 &&
            expanded.AsSpan().EndsWith(data), "Wrong complex argument length or expanded contents.");

        // Transaction 2 already installed revision 1. A control reply cannot
        // roll back its own update or jump ahead of the last issued update.
        long transaction = 8, revision = 2;
        foreach (var invalid in new long[] { 0, -1, 3, 6 })
        {
            var rejected = peer.SetResponseCompressionAsync(true, ct).AsTask();
            (await wire.ReadAsync(16, local, transaction)).End([6, 0, 9, 0, 0, 0, .. I64(revision), 1]);
            await wire.QueryAsync(local, transaction, 6, [.. new byte[8], .. I64(invalid)]);
            await ExpectAsync<SharpLinkException>(() => rejected.WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.ProtocolViolation);
            transaction++;
            revision++;
        }

        var earlier = peer.SetResponseCompressionAsync(false, ct).AsTask();
        (await wire.ReadAsync(16, local, 12)).End([6, 0, 9, 0, 0, 0, .. I64(6), 0]);
        var later = peer.SetResponseCompressionAsync(true, ct).AsTask();
        (await wire.ReadAsync(16, local, 13)).End([6, 0, 9, 0, 0, 0, .. I64(7), 1]);
        await wire.QueryAsync(local, 13, 6, [.. new byte[8], .. I64(7)]);
        await wire.QueryAsync(local, 12, 6, [.. new byte[8], .. I64(7)]);
        Check(await earlier.WaitAsync(ct) == 7 && await later.WaitAsync(ct) == 7,
            "A later concurrent preference was already applied.");

        var mismatched = peer.SetResponseCompressionAsync(false, ct).AsTask();
        (await wire.ReadAsync(16, local, 14)).End([6, 0, 9, 0, 0, 0, .. I64(8), 0]);
        await wire.QueryAsync(local, 14, 8, [.. new byte[8], .. I64(8)]);
        await ExpectAsync<SharpLinkException>(() => mismatched.WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.ProtocolViolation);

        // Eight inbound requests and nine outbound requests, including cancellation and errors.
        // Both directions start closing before the last in-boundary result is available.
        var closing = peer.InitiateGoAwayAsync(cancellationToken: ct).AsTask();
        await wire.WriteAsync(10, local, 0, I64(9));
        (await wire.ReadAsync(10, remote, 0)).End(I64(8));
        await wire.WriteAsync(14, remote, 4, [0, 0xFF, 0x8B, 4]);
        (await wire.ReadAsync(15, remote, 4)).End([0, 0xFF, 0x8B, 4]);
        Check(!closing.IsCompleted && !echo.IsCompleted, "GoAway completed an in-boundary call.");
        // Return the standalone byte[] codec value without its generated argument length.
        await wire.WriteAsync(5, local, 9, [.. new byte[9], .. expanded[4..]]);
        Check((await echo.WaitAsync(ct)).SequenceEqual(data), "Draining lost a valid response.");
        (await wire.ReadAsync(11, remote, 0)).End([]);
        Check(!closing.IsCompleted, "Local Drained was mistaken for peer Drained.");
        await wire.WriteAsync(11, local, 0, []);
        await closing.WaitAsync(ct);
        await peer.Completion.WaitAsync(ct);
        Check(!peer.IsActive, "Session remained active after both directions drained.");
    }

    [Test]
    [Arguments("minor")]
    [Arguments("required-capability")]
    [Arguments("required-extension")]
    [Arguments("duplicate-credentials")]
    [Arguments("short-extension")]
    [Arguments("bad-direction")]
    [Arguments("auth-rejection")]
    [Arguments("wrong-ready")]
    [Arguments("selector-before-ready")]
    [Arguments("coordination-disabled")]
    public async Task IndependentPeerRejectsInvalidNegotiationBeforePublication(string failure)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new SocketClientTransportFactory(listener.LocalEndPoint!)).AllowAnonymous("wire").Build();
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        await using var connection = await listener.AcceptAsync(ct);
        var wire = new WirePeer(connection, ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
        (await wire.ReadAsync(0, 0, 0)).End(hello);
        byte[] ack = failure switch
        {
            "minor" => [1, 0, .. hello[2..]],
            "required-capability" => [.. hello[..10], .. I64(9), .. hello[18..]],
            "coordination-disabled" => [.. hello[..2], .. I64(7), .. I64(5), .. hello[18..]],
            "required-extension" => [.. hello, 0x45, 0x80, 0, 0, 0, 0],
            "duplicate-credentials" => [.. hello, 1, 0, 0, 0, 0, 0],
            "short-extension" => [.. hello, 0x45, 0, 2, 0, 0, 0, 1],
            "bad-direction" => [.. hello, 3, 0, 1, 0, 0, 0, 2],
            "auth-rejection" or "wrong-ready" or "selector-before-ready" => hello,
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
        if (failure == "auth-rejection")
            await wire.QueryAsync(1, 0, 4, [2, 0, 0, 0, 0, 0, 0, 0]);
        else await wire.WriteAsync(1, 0, 0, ack);
        if (failure is "wrong-ready" or "selector-before-ready")
        {
            (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
            Check(!opening.IsCompleted && node.Peers.Sessions.Count == 0, "Ready was published prematurely.");
            if (failure == "wrong-ready") await wire.QueryAsync(1, 0, 3, [1]);
            else
            {
                var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
                await wire.WriteAsync(2, 1, 1, [.. WireView(contract.ContractId, contract.Methods[0]), 0x47, 1, 3]);
                (await wire.ReadAsync(3, 1, 1)).End([7, 0, 0, 0, 0, 0, 0, 0]);
            }
        }
        var expected = failure == "auth-rejection" ? SharpLinkErrorCode.AuthenticationRejected : SharpLinkErrorCode.ProtocolViolation;
        await ExpectAsync<SharpLinkException>(() => opening.WaitAsync(ct), e => e.Code == expected);
        Check(node.Peers.Sessions.Count == 0, "Handshake failure published a peer.");
    }

    [Test]
    [Arguments("drained-first")]
    [Arguments("future-boundary")]
    [Arguments("wrong-direction")]
    [Arguments("duplicate-boundary")]
    public async Task IndependentPeerRequiresValidGoAwayBeforeDrained(string failure)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new SocketClientTransportFactory(listener.LocalEndPoint!)).AllowAnonymous("wire").Build();
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        await using var connection = await listener.AcceptAsync(ct);
        var wire = new WirePeer(connection, ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
        (await wire.ReadAsync(0, 0, 0)).End(hello);
        await wire.WriteAsync(1, 0, 0, [.. hello, 3, 0, 1, 0, 0, 0, 1]);
        (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
        await wire.QueryAsync(1, 0, 3, []);
        var peer = await opening.WaitAsync(ct);
        Check(peer.IsActive && !peer.CanInvoke, "Outbound-only extension was ignored.");
        switch (failure)
        {
            case "drained-first": await wire.WriteAsync(11, 0, 0, []); break;
            case "future-boundary": await wire.WriteAsync(10, 0, 0, I64(1)); break;
            case "wrong-direction": await wire.WriteAsync(10, 1, 0, I64(0)); break;
            case "duplicate-boundary":
                await wire.WriteAsync(10, 0, 0, I64(0));
                (await wire.ReadAsync(10, 1, 0)).End(I64(0));
                (await wire.ReadAsync(11, 1, 0)).End([]);
                await wire.WriteAsync(10, 0, 0, I64(0));
                break;
            default: throw new ArgumentOutOfRangeException(nameof(failure));
        }
        await peer.Completion.WaitAsync(ct);
        Check(!peer.IsActive && node.Peers.Sessions.Count == 0, "Invalid shutdown sequence kept the session registered.");
    }
}
