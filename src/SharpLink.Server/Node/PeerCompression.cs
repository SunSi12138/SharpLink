using System.Buffers.Binary;
using System.IO;

namespace SharpLink;

/// <summary>Node-wide live decoder reservations and cumulative encoded business payloads.</summary>
public readonly record struct NodeCompressionSnapshot(int ActiveDecoders, long CompressedBytes, long ExpandedBytes,
    long CompressedRequests, long CompressedResponses, long SavedBytes);

public sealed partial class SharpLinkNode
{
    private readonly Guid _compressionOwner = Guid.NewGuid();
    private readonly Lock _decodeGate = new();
    private int _decoders;
    private long _compressedBytes, _expandedBytes, _compressedRequests, _compressedResponses, _savedBytes;
    private long _compressionRevision;
    private volatile CompressionSendPolicySnapshot _requests = CompressionSendPolicySnapshot.CreateInitial(new());
    private volatile CompressionSendPolicySnapshot _responses = CompressionSendPolicySnapshot.CreateInitial(new());

    /// <summary>Current sending policy revision, shared by requests and responses.</summary>
    public long CompressionRevision => Volatile.Read(ref _compressionRevision);
    /// <summary>Current compression policy revision and owner, including the initial revision zero.</summary>
    public RpcChangeRevision CompressionRevisionStamp => new(PublisherEpoch, _compressionOwner, CompressionRevision);

    /// <summary>Current usage and savings across all session directions.</summary>
    public NodeCompressionSnapshot CompressionSnapshot
    {
        get
        {
            lock (_decodeGate) return new(_decoders, _compressedBytes, _expandedBytes, _compressedRequests, _compressedResponses, _savedBytes);
        }
    }

    /// <summary>Changes adaptive compression for subsequent physical attempts.</summary>
    public ValueTask<ChangeReceipt> UpdateCompressionAsync(SharpLinkCompressionSendPolicy policy, bool responses = false,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        var revision = expectedRevision ?? CompressionRevision;
        var next = CompressionSendPolicySnapshot.CreateValidated(policy);
        lock (_gate)
        {
            CheckMutable(cancellationToken);
            if (_compressionRevision != revision) throw Conflict();
            if (responses) _responses = next;
            else _requests = next;
            return new(RecordChange(_compressionOwner, ++_compressionRevision, new Retirement([])));
        }
    }

    /// <summary>Returns an expected rejection as a structured result.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryUpdateCompressionAsync(SharpLinkCompressionSendPolicy policy,
        bool responses = false, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => UpdateCompressionAsync(policy, responses, expectedRevision, cancellationToken));

    internal CompressionSendPolicySnapshot SendPolicy(bool response) => response ? _responses : _requests;

    internal void RecordCompression(bool response, int saved)
    {
        lock (_decodeGate)
        {
            if (response) _compressedResponses++;
            else _compressedRequests++;
            _savedBytes += saved;
        }
    }

    // A request, reply or item can wait before the decoder takes ownership.
    // A parsed reply embeds this lease to keep just one allocation.
    internal class CompressedInput : IDisposable
    {
        private SharpLinkNode? _owner;
        private readonly int _bytes;

        internal CompressedInput(SharpLinkNode owner, int bytes)
        {
            if (bytes == 0) return;
            lock (owner._decodeGate) owner.ChargeCompressed(bytes);
            _owner = owner;
            _bytes = bytes;
        }

        public void Dispose()
        {
            var node = Interlocked.Exchange(ref _owner, null);
            if (node != null) lock (node._decodeGate) node._compressedBytes -= _bytes;
        }
    }

    private void ChargeCompressed(int bytes)
    {
        if (_compressedBytes + bytes > Limits.MaxCompressedBytes)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                SharpLinkErrorDetails.ResourceExhausted.ServerRetainedCompressedBytes, "Compressed byte capacity exhausted.");
        _compressedBytes += bytes;
    }

    // The result remains charged until the consumer has finished reading it.
    internal sealed class Expansion(SharpLinkNode owner, int size) : IBufferWriter<byte>, IDisposable
    {
        private SharpLinkNode? _owner = owner;
        private readonly byte[] _bytes = new byte[size];
        internal int Written { get; private set; }
        internal ReadOnlyMemory<byte> Bytes => _bytes;

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _bytes.Length - Written);
            Written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
            if (Math.Max(1, sizeHint) > _bytes.Length - Written) throw new InvalidDataException("Expansion overflow.");
            return _bytes.AsMemory(Written);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public void Dispose()
        {
            var node = Interlocked.Exchange(ref _owner, null);
            if (node != null) lock (node._decodeGate) node._expandedBytes -= _bytes.Length;
        }
    }

    internal Expansion Expand(ISharpLinkCompressionProvider provider, ReadOnlyMemory<byte> data, int size,
        CancellationToken token, CompressedInput? retained = null)
    {
        using var input = retained;
        var charge = retained == null ? data.Length : 0;
        lock (_decodeGate)
        {
            if (_decoders >= Limits.MaxDecoders)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    SharpLinkErrorDetails.ResourceExhausted.ServerDecodeConcurrency, "Decoder capacity exhausted.");
            if (_expandedBytes + size > Limits.MaxExpandedBytes)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    SharpLinkErrorDetails.ResourceExhausted.ServerDecodedBytes, "Expanded byte capacity exhausted.");
            ChargeCompressed(charge);
            ++_decoders;
            _expandedBytes += size;
        }
        bool transferred = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var output = new Expansion(this, size);
            provider.Decompress(new ReadOnlySequence<byte>(data), output, size, token);
            token.ThrowIfCancellationRequested();
            if (output.Written != size) throw new InvalidDataException("Incorrect expanded length.");
            transferred = true;
            return output;
        }
        // A provider can stop its own work independently of the RPC.
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "Invalid compressed payload.", error);
        }
        finally
        {
            lock (_decodeGate)
            {
                --_decoders;
                _compressedBytes -= charge;
                if (!transferred) _expandedBytes -= size;
            }
        }
    }
}

public sealed partial class PeerSession
{
    private SharpLinkCompressionProviderBinding? _compression;
    private readonly Lock _preferenceGate = new();
    private long _sentPreference, _appliedPreference;
    private bool _allowResponses = true;

    /// <summary>Exact negotiated business compression token, or null for a raw session.</summary>
    public string? CompressionProfile => _compression?.WireProfile;

    /// <summary>Waits until the remote sender acknowledges the response preference revision.</summary>
    public async ValueTask<long> SetResponseCompressionAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (enabled && _compression == null)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Compression was not negotiated.");
        var revision = Interlocked.Increment(ref _sentPreference);
        if (revision <= 0) throw PeerFrame.Protocol();
        var result = await QueryAsync(6, PeerFrame.Encode(w => { w.Write(revision); w.Write(enabled); }), cancellationToken)
            .ConfigureAwait(false);
        if (result.Length != 8) throw PeerFrame.Protocol();
        var applied = BinaryPrimitives.ReadInt64LittleEndian(result);
        // Concurrent requests may be applied out of order, but the peer cannot
        // acknowledge an earlier revision or one we have never issued.
        if (applied < revision || applied > Volatile.Read(ref _sentPreference)) throw PeerFrame.Protocol();
        return applied;
    }

    private byte[] ApplyPreference(byte[] payload)
    {
        if (payload.Length != 9 || payload[8] > 1) throw PeerFrame.Protocol();
        var revision = BinaryPrimitives.ReadInt64LittleEndian(payload);
        if (revision <= 0) throw PeerFrame.Protocol();
        bool enabled = payload[8] == 1;
        var receipt = new byte[sizeof(long)];
        lock (_preferenceGate)
        {
            // The receipt identifies the effective setting by revision alone.
            // Only an identical replay can acknowledge the same revision.
            if (revision == _appliedPreference && enabled != _allowResponses) throw PeerFrame.Protocol();
            if (revision > _appliedPreference)
            {
                _allowResponses = enabled;
                _appliedPreference = revision;
            }
            BinaryPrimitives.WriteInt64LittleEndian(receipt, _appliedPreference);
        }
        return receipt;
    }

    private CompressionSendPolicySnapshot? CapturePolicy(bool response)
    {
        if (_compression == null) return null;
        if (!response) return _node.SendPolicy(false);
        lock (_preferenceGate) return _allowResponses ? _node.SendPolicy(true) : null;
    }

    private static bool MayCompress(int length,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] CompressionSendPolicySnapshot? policy)
        => policy is { Enabled: true } && length >= policy.MinimumPayloadBytes && length > 5;

    // Encoding precedes admission to the send queue. Give a provider the
    // remaining logical budget, then refresh it again before submission.
    private ReadOnlyMemory<byte> EncodeRequest(ReadOnlyMemory<byte> bytes, CompressionSendPolicySnapshot policy,
        RpcDeadline deadline, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        var remaining = deadline.GetRemaining(_node.Clock);
        if (remaining <= TimeSpan.Zero) throw Deadline();
        var customClock = !ReferenceEquals(_node.Clock, TimeProvider.System);
        using var budget = new DeadlineCancellation(customClock ? Timeout.InfiniteTimeSpan : remaining,
            _node.Clock, caller, _closed.Token);
        if (customClock) budget.ArmOutbound(ref deadline, _node.Clock);
        try
        {
            budget.Token.ThrowIfCancellationRequested();
            var encoded = EncodeBusiness(bytes, false, policy, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            return encoded;
        }
        catch (OperationCanceledException) when (budget.TimedOut) { throw Deadline(); }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { throw new OperationCanceledException(caller); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { throw Unavailable(); }
    }

    private ReadOnlyMemory<byte> EncodeBusiness(ReadOnlyMemory<byte> bytes, bool response, CompressionSendPolicySnapshot? policy,
        CancellationToken token)
    {
        if (bytes.Length > _maxPayload) throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Business payload too large.");
        if (_compression is not { } compression) return bytes;
        if (MayCompress(bytes.Length, policy))
        {
            var writer = _node.RuntimeContext.Buffers.Rent(bytes.Length);
            try
            {
                if (compression.Provider.TryCompress(new ReadOnlySequence<byte>(bytes), writer, bytes.Length, token)
                    && policy.IsBeneficial(bytes.Length, writer.WrittenCount + 5))
                {
                    // A provider may finish successfully after its budget expired.
                    token.ThrowIfCancellationRequested();
                    var encoded = new byte[writer.WrittenCount + 5];
                    encoded[0] = 1;
                    BinaryPrimitives.WriteInt32LittleEndian(encoded.AsSpan(1), bytes.Length);
                    writer.WrittenSpan.CopyTo(encoded.AsSpan(5));
                    _node.RecordCompression(response, bytes.Length - encoded.Length);
                    return encoded;
                }
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new SharpLinkCompressionProviderException(SharpLinkErrorCode.Internal,
                    $"Compression provider '{compression.WireProfile}' stopped before submission.", error);
            }
            finally { _node.RuntimeContext.Buffers.Return(writer); }
        }
        var raw = new byte[bytes.Length + 1];
        bytes.CopyTo(raw.AsMemory(1));
        return raw;
    }

    internal readonly record struct DecodedPayload(ReadOnlyMemory<byte> Bytes, IDisposable? Owner = null) : IDisposable
    {
        public void Dispose() => Owner?.Dispose();
    }

    private int ExpandedSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 5 || bytes[0] != 1) throw PeerFrame.Protocol();
        var size = BinaryPrimitives.ReadInt32LittleEndian(bytes[1..]);
        return size > 0 && size <= _maxPayload ? size : throw PeerFrame.Protocol();
    }

    private int CompressedSize(ReadOnlyMemory<byte> bytes)
    {
        if (_compression == null || bytes.IsEmpty || bytes.Span[0] == 0) return 0;
        _ = ExpandedSize(bytes.Span);
        return bytes.Length - 5;
    }

    private SharpLinkNode.CompressedInput? RetainInput(ReadOnlyMemory<byte> bytes)
    {
        int size = CompressedSize(bytes);
        return size == 0 ? null : new(_node, size);
    }

    private DecodedPayload DecodeBusiness(ReadOnlyMemory<byte> bytes, CancellationToken token,
        SharpLinkNode.CompressedInput? retained = null)
    {
        if (_compression is not { } compression) return new(bytes);
        if (bytes.IsEmpty) throw PeerFrame.Protocol();
        if (bytes.Span[0] == 0) return new(bytes[1..]);
        var size = ExpandedSize(bytes.Span);
        var expanded = _node.Expand(compression.Provider, bytes[5..], size, token, retained);
        return new(expanded.Bytes, expanded);
    }

    private static HashSet<string> ReadProfiles(byte[] bytes)
    {
        using var profiles = PeerFrame.Decode(bytes);
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (profiles.BaseStream.Position < bytes.Length)
        {
            var token = profiles.ReadString();
            SharpLinkCompressionProfile.Validate(token, nameof(bytes));
            if (!names.Add(token) || names.Count > SharpLinkCompressionOptions.MaxProviders) throw PeerFrame.Protocol();
        }
        return names;
    }
}
