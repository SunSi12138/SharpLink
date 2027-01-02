namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // A request carries a length prefix for its argument in addition to
    // the byte array's own length. Empty and [0] each identify one value.
    private sealed class EmptyRepresentationProvider(bool emptyRequest) : ISharpLinkCompressionProvider
    {
        private static readonly byte[] Response = [.. I32(4096), .. new byte[4096]];
        private static readonly byte[] Request = [.. I32(Response.Length), .. Response];
        private byte[] Empty => emptyRequest ? Request : Response;
        private byte[] Marked => emptyRequest ? Response : Request;
        public string WireProfile => emptyRequest ? "test.empty-request/v1" : "test.empty-response/v1";
        internal int Literals, Decodes;

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = input.ToArray();
            if (bytes.AsSpan().SequenceEqual(Empty)) return true;
            if (maxOutputBytes == 0) return false;
            if (bytes.AsSpan().SequenceEqual(Marked))
            {
                output.Write(new byte[] { 0 });
                return true;
            }
            output.Write(new byte[] { 1 });
            Interlocked.Increment(ref Literals);
            if (bytes.Length >= maxOutputBytes) return false;
            output.Write(bytes);
            return true;
        }

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Decodes);
            var bytes = input.ToArray();
            ReadOnlySpan<byte> result = bytes switch
            {
                [] => Empty,
                [0] => Marked,
                [1, ..] => bytes.AsSpan(1),
                _ => throw new InvalidDataException()
            };
            if (result.Length > maxOutputBytes) throw new InvalidDataException();
            output.Write(result);
        }
    }

    [Test]
    public async Task EmptyRepresentationRetainsExpansionUntilCancelledHandlerExits()
    {
        await CheckEmptyRepresentationAsync(emptyRequest: true);
        await CheckEmptyRepresentationAsync(emptyRequest: false);
    }

    private static async Task CheckEmptyRepresentationAsync(bool emptyRequest)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var provider = new EmptyRepresentationProvider(emptyRequest);
        using var runtime = new SharpLinkRuntimeContextBuilder()
            .Configure(o => o.Compression.Providers.Add(provider)).Build();
        static NodeLimits Exact(int size) => new() { MaxExpandedBytes = size, MaxCompressedBytes = 1, MaxDecoders = 1 };
        var pipe = "n5-empty-representation-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseRuntimeContext(runtime).UseLimits(Exact(4104)).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .UseRuntimeContext(runtime).UseLimits(Exact(4100)).Build();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var counter = new Counter(0)
        {
            Nested = async (length, token) =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await resume.Task.WaitAsync(ct);
                token.ThrowIfCancellationRequested();
                return length;
            }
        };
        await using var service = await server.CreateServiceAsync<IObservedRead>(
            new ObservedRead { Callback = counter }, Expose.On("api"), ct);
        await using var echo = await server.CreateServiceAsync<ICompressionService>(
            new CompressionService(), Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("dial", ct);
        var proxy = peer.GetProxy<ICompressionService>();
        var payload = new byte[4096];
        var pending = peer.GetProxy<IObservedRead>().Read(payload, caller.Token).AsTask();
        var held = new NodeCompressionSnapshot(0, 0, 4104, 0, 0, 0);
        try
        {
            await entered.Task.WaitAsync(ct);
            Check(server.CompressionSnapshot == held && provider.Decodes == 1,
                $"Expected one held expansion, got {server.CompressionSnapshot} and {provider.Decodes} decodes.");
            await caller.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            await cancelled.Task.WaitAsync(ct);
            await ExpectAsync<SharpLinkException>(() => proxy.EchoBytesAsync(payload).AsTask().WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
                    e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.ServerDecodedBytes);

            // A rejected candidate leaves its literal marker in the scratch writer.
            // Both directions must still deliver the original bytes without a decoder.
            var literal = (byte[])payload.Clone();
            literal[^1] = 42;
            Check((await proxy.EchoBytesAsync(literal).AsTask().WaitAsync(ct)).SequenceEqual(literal) &&
                provider.Literals == 2 && provider.Decodes == 1 && server.CompressionSnapshot == held,
                "An unprofitable candidate damaged the raw echo or consumed the running handler's budget.");
        }
        finally { resume.TrySetResult(); }
        await (await service.RemoveServiceAsync(cancellationToken: ct)).Retirement.WaitAsync(ct);
        Check(server.CompressionSnapshot == default, "The cancelled handler retained its expanded input.");
        Check((await proxy.EchoBytesAsync(payload).AsTask().WaitAsync(ct)).SequenceEqual(payload) &&
            provider.Decodes == 3 && server.CompressionSnapshot == new NodeCompressionSnapshot(0, 0, 0, 0, 1, emptyRequest ? 4094 : 4095) &&
            client.CompressionSnapshot == new NodeCompressionSnapshot(0, 0, 0, 3, 0, 3 * (emptyRequest ? 4099 : 4098)) && peer.IsActive,
            "The empty representation did not recover at the exact expansion limit.");
    }
}
