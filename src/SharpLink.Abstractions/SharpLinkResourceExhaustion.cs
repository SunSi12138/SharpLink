namespace SharpLink.Abstractions;

internal static class SharpLinkResourceExhaustion
{
    internal const string Unspecified = "unspecified";
    internal const string ServerCallCapacity = "server_call_capacity";
    internal const string PerConnectionCallCapacity = "per_connection_call_capacity";
    internal const string AdmissionConcurrency = "admission_concurrency";
    internal const string AdmissionQueue = "admission_queue";
    internal const string AdmissionRate = "admission_rate";
    internal const string AdmissionPartitionCapacity = "admission_partition_capacity";
    internal const string AdmissionOther = "admission_other";
    internal const string PendingRequestCapacity = "pending_request_capacity";
    internal const string SendQueueCapacity = "send_queue_capacity";
    internal const string ServerDecodeConcurrency = "server_decode_concurrency";
    internal const string ServerRetainedCompressedBytes = "server_retained_compressed_bytes";
    internal const string ServerDecodedBytes = "server_decoded_bytes";
    internal const string ServerDecodeQueue = "server_decode_queue";
    internal const string ServerPreAdmissionStreamBytes = "server_pre_admission_stream_bytes";
    internal const string PreparedBindingCapacity = "prepared_binding_capacity";

    private const string MsgAdmissionQueueCount =
        "Server admission rejected the call (admission_queue; queue/queue_count).";
    private const string MsgAdmissionQueueBytes =
        "Server admission rejected the call (admission_queue; queue/queue_bytes).";
    private const string MsgAdmissionGlobalConcurrency =
        "Server admission rejected the call (admission_concurrency; global/concurrency).";
    private const string MsgAdmissionContractConcurrency =
        "Server admission rejected the call (admission_concurrency; contract/concurrency).";
    private const string MsgAdmissionMethodConcurrency =
        "Server admission rejected the call (admission_concurrency; method/concurrency).";
    private const string MsgAdmissionPartitionConcurrency =
        "Server admission rejected the call (admission_concurrency; partition/concurrency).";
    private const string MsgAdmissionGlobalRate =
        "Server admission rejected the call (admission_rate; global/rate).";
    private const string MsgAdmissionContractRate =
        "Server admission rejected the call (admission_rate; contract/rate).";
    private const string MsgAdmissionMethodRate =
        "Server admission rejected the call (admission_rate; method/rate).";
    private const string MsgAdmissionPartitionRate =
        "Server admission rejected the call (admission_rate; partition/rate).";
    private const string MsgAdmissionQueuePartitionCapacity =
        "Server admission rejected the call (admission_partition_capacity; queue/partition_capacity).";
    private const string MsgAdmissionPartitionCapacity =
        "Server admission rejected the call (admission_partition_capacity; partition/partition_capacity).";
    private const string MsgAdmissionPreAdmissionStreamBytes =
        "Server admission rejected the call (server_pre_admission_stream_bytes; server/pre_admission_stream_bytes).";

    internal static string FormatAdmissionRejectionMessage(
        string resourceExhaustionReason,
        string scope,
        string reason)
        => (resourceExhaustionReason, scope, reason) switch
        {
            (AdmissionQueue, "queue", "queue_count") => MsgAdmissionQueueCount,
            (AdmissionQueue, "queue", "queue_bytes") => MsgAdmissionQueueBytes,
            (AdmissionConcurrency, "global", "concurrency") => MsgAdmissionGlobalConcurrency,
            (AdmissionConcurrency, "contract", "concurrency") => MsgAdmissionContractConcurrency,
            (AdmissionConcurrency, "method", "concurrency") => MsgAdmissionMethodConcurrency,
            (AdmissionConcurrency, "partition", "concurrency") => MsgAdmissionPartitionConcurrency,
            (AdmissionRate, "global", "rate") => MsgAdmissionGlobalRate,
            (AdmissionRate, "contract", "rate") => MsgAdmissionContractRate,
            (AdmissionRate, "method", "rate") => MsgAdmissionMethodRate,
            (AdmissionRate, "partition", "rate") => MsgAdmissionPartitionRate,
            (AdmissionPartitionCapacity, "queue", "partition_capacity") => MsgAdmissionQueuePartitionCapacity,
            (AdmissionPartitionCapacity, "partition", "partition_capacity") => MsgAdmissionPartitionCapacity,
            (ServerPreAdmissionStreamBytes, "server", "pre_admission_stream_bytes") => MsgAdmissionPreAdmissionStreamBytes,
            _ => $"Server admission rejected the call ({resourceExhaustionReason}; {scope}/{reason})."
        };

    internal static bool TryMatchCanonicalMessage(
        ushort detailCode,
        ReadOnlySpan<byte> utf8Bytes,
        out string message)
    {
        switch (detailCode)
        {
            case SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue:
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_queue; queue/queue_count)."u8))
                {
                    message = MsgAdmissionQueueCount;
                    return true;
                }
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_queue; queue/queue_bytes)."u8))
                {
                    message = MsgAdmissionQueueBytes;
                    return true;
                }
                break;
            case SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency:
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_concurrency; global/concurrency)."u8))
                {
                    message = MsgAdmissionGlobalConcurrency;
                    return true;
                }
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_concurrency; contract/concurrency)."u8))
                {
                    message = MsgAdmissionContractConcurrency;
                    return true;
                }
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_concurrency; method/concurrency)."u8))
                {
                    message = MsgAdmissionMethodConcurrency;
                    return true;
                }
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_concurrency; partition/concurrency)."u8))
                {
                    message = MsgAdmissionPartitionConcurrency;
                    return true;
                }
                break;
            case SharpLinkErrorDetails.ResourceExhausted.AdmissionRate:
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_rate; global/rate)."u8))
                {
                    message = MsgAdmissionGlobalRate;
                    return true;
                }
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_rate; contract/rate)."u8))
                {
                    message = MsgAdmissionContractRate;
                    return true;
                }
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_rate; method/rate)."u8))
                {
                    message = MsgAdmissionMethodRate;
                    return true;
                }
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_rate; partition/rate)."u8))
                {
                    message = MsgAdmissionPartitionRate;
                    return true;
                }
                break;
            case SharpLinkErrorDetails.ResourceExhausted.AdmissionPartitionCapacity:
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_partition_capacity; queue/partition_capacity)."u8))
                {
                    message = MsgAdmissionQueuePartitionCapacity;
                    return true;
                }
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (admission_partition_capacity; partition/partition_capacity)."u8))
                {
                    message = MsgAdmissionPartitionCapacity;
                    return true;
                }
                break;
            case SharpLinkErrorDetails.ResourceExhausted.ServerPreAdmissionStreamBytes:
                if (utf8Bytes.SequenceEqual(
                        "Server admission rejected the call (server_pre_admission_stream_bytes; server/pre_admission_stream_bytes)."u8))
                {
                    message = MsgAdmissionPreAdmissionStreamBytes;
                    return true;
                }
                break;
        }

        message = string.Empty;
        return false;
    }

    internal static SharpLinkException Create(string reason, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new SharpLinkException(
            SharpLinkErrorCode.ResourceExhausted,
            GetDetailCode(reason),
            message);
    }

    internal static SharpLinkException CreateWire(string reason, string message)
        => Create(reason, message);

    internal static SharpLinkException CreateRemote(
        SharpLinkErrorCode code,
        ushort detailCode,
        string message)
        => new(code, detailCode, message);



    internal static string GetReason(Exception exception)
        => exception is SharpLinkException
        {
            Code: SharpLinkErrorCode.ResourceExhausted
        } sharpLinkException
            ? GetReason(sharpLinkException.DetailCode)
            : Unspecified;

    internal static ushort GetDetailCode(string reason)
        => reason switch
        {
            ServerCallCapacity => SharpLinkErrorDetails.ResourceExhausted.ServerCallCapacity,
            PerConnectionCallCapacity => SharpLinkErrorDetails.ResourceExhausted.PerConnectionCallCapacity,
            AdmissionConcurrency => SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency,
            AdmissionQueue => SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue,
            AdmissionRate => SharpLinkErrorDetails.ResourceExhausted.AdmissionRate,
            AdmissionPartitionCapacity => SharpLinkErrorDetails.ResourceExhausted.AdmissionPartitionCapacity,
            AdmissionOther => SharpLinkErrorDetails.ResourceExhausted.AdmissionOther,
            PendingRequestCapacity => SharpLinkErrorDetails.ResourceExhausted.PendingRequestCapacity,
            SendQueueCapacity => SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity,
            ServerDecodeConcurrency => SharpLinkErrorDetails.ResourceExhausted.ServerDecodeConcurrency,
            ServerRetainedCompressedBytes => SharpLinkErrorDetails.ResourceExhausted.ServerRetainedCompressedBytes,
            ServerDecodedBytes => SharpLinkErrorDetails.ResourceExhausted.ServerDecodedBytes,
            ServerDecodeQueue => SharpLinkErrorDetails.ResourceExhausted.ServerDecodeQueue,
            ServerPreAdmissionStreamBytes => SharpLinkErrorDetails.ResourceExhausted.ServerPreAdmissionStreamBytes,
            PreparedBindingCapacity => SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity,
            _ => SharpLinkErrorDetails.ResourceExhausted.Unspecified
        };

    internal static string GetReason(ushort detailCode)
        => detailCode switch
        {
            SharpLinkErrorDetails.ResourceExhausted.ServerCallCapacity => ServerCallCapacity,
            SharpLinkErrorDetails.ResourceExhausted.PerConnectionCallCapacity => PerConnectionCallCapacity,
            SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency => AdmissionConcurrency,
            SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue => AdmissionQueue,
            SharpLinkErrorDetails.ResourceExhausted.AdmissionRate => AdmissionRate,
            SharpLinkErrorDetails.ResourceExhausted.AdmissionPartitionCapacity => AdmissionPartitionCapacity,
            SharpLinkErrorDetails.ResourceExhausted.AdmissionOther => AdmissionOther,
            SharpLinkErrorDetails.ResourceExhausted.PendingRequestCapacity => PendingRequestCapacity,
            SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity => SendQueueCapacity,
            SharpLinkErrorDetails.ResourceExhausted.ServerDecodeConcurrency => ServerDecodeConcurrency,
            SharpLinkErrorDetails.ResourceExhausted.ServerRetainedCompressedBytes => ServerRetainedCompressedBytes,
            SharpLinkErrorDetails.ResourceExhausted.ServerDecodedBytes => ServerDecodedBytes,
            SharpLinkErrorDetails.ResourceExhausted.ServerDecodeQueue => ServerDecodeQueue,
            SharpLinkErrorDetails.ResourceExhausted.ServerPreAdmissionStreamBytes => ServerPreAdmissionStreamBytes,
            SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity => PreparedBindingCapacity,
            _ => Unspecified
        };
}
