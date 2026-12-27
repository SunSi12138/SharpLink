using System;
using System.Threading.Tasks;
using BenchmarkDotNet.Running;

namespace SharpLink.Benchmarks;

public static class Program
{
    public static async Task Main(string[] args)
    {
#if SHARPLINK_OTEL_EVIDENCE
        if (args.Length > 0 && string.Equals(args[0], "--otel-meter-evidence", StringComparison.Ordinal))
        {
            OtelMeterEvidenceRunner.Run(args[1..]);
            return;
        }
#endif
        if (args is ["--tls13-rpc", ..])
        {
            await Tls13RpcRunner.RunAsync(args[1..]);
            return;
        }
        if (args is ["--activity-tag-allocation"])
        {
            ActivityTagAllocationProbe.Run();
            return;
        }
        if (args is ["--rpc-feature-typed-allocation", ..])
        {
            await RpcTypedAllocationRunner.RunAsync(args[1..]);
            return;
        }
        if (args is ["--rpc-feature-oneway-allocation" or "--rpc-feature-oneway-performance", ..])
        {
            await RpcOneWayMatrixRunner.RunAsync(args[1..], timed: args[0] == "--rpc-feature-oneway-performance");
            return;
        }
        if (args.Length > 0 && string.Equals(args[0], "--rpc-feature-oneway", StringComparison.Ordinal))
        {
            await RpcOneWayFeatureRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(args[0], "--rpc-feature-admission-compression", StringComparison.Ordinal))
        {
            await RpcAdmissionCompressionFeatureRunner.RunAsync(args[1..]);
            return;
        }
        if (args is ["--rpc-tcp-mixed", ..])
        {
            await RpcTcpMixedRunner.RunAsync(args[1..]);
            return;
        }
        if (args is ["--rpc-feature-unary-split", ..])
        {
            await RpcUnarySplitFeatureRunner.RunAsync(args[1..]);
            return;
        }
        if (args is ["--rpc-feature-admission-retry", ..])
        {
            await RpcAdmissionRetryFeatureRunner.RunAsync(args[1..]);
            return;
        }
        if (args is ["--rpc-feature-call-lifetime", ..])
        {
            await RpcCallLifetimeFeatureRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(args[0], "--rpc-feature-unary-controls", StringComparison.Ordinal))
        {
            await RpcUnaryFeatureRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(args[0], "--rpc-feature-named-credit", StringComparison.Ordinal))
        {
            await RpcNamedCreditMatrixRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--zstd-evidence", StringComparison.Ordinal))
        {
            await CompressionZstdEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--dynamic-compression-policy-evidence", StringComparison.Ordinal))
        {
            await CompressionDynamicPolicyEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--rpc-session-flush-policy-evidence", StringComparison.Ordinal))
        {
            await RpcSessionFlushPolicyEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--rpc-allocation-baseline", StringComparison.Ordinal))
        {
            await RpcAllocationBaselineRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--rpc-feature-performance", StringComparison.Ordinal))
        {
            await RpcFeaturePerformanceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--allocation-gate", StringComparison.Ordinal))
        {
            await AllocationGateRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--wakeup-late-registration-evidence", StringComparison.Ordinal))
        {
            WakeupLateRegistrationEvidenceRunner.Run(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(args[0], "--all-push-meter-diagnostic", StringComparison.Ordinal))
        {
            AllPushMeterAllocationProbe.RunDiagnostic(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(args[0], "--observable-meter-evidence", StringComparison.Ordinal))
        {
            ObservableMeterAllocationProbe.RunEvidence(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--allocation-gate-self-test", StringComparison.Ordinal))
        {
            AllocationGateRunner.RunSelfTests(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--server-call-admission-smoke-test", StringComparison.Ordinal))
        {
            await ServerCallAdmissionHotPathBenchmarks.RunSmokeTestAsync();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--unsafe-blit-padding-evidence", StringComparison.Ordinal))
        {
            UnsafeBlitPaddingEvidenceRunner.Run(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--feature-evidence", StringComparison.Ordinal))
        {
            await FeatureEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--summarize-feature-evidence", StringComparison.Ordinal))
        {
            await FeatureEvidenceRunner.SummarizeAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--generated-abi-streaming-evidence", StringComparison.Ordinal))
        {
            await GeneratedAbiStreamingEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--summarize-generated-abi-streaming-evidence", StringComparison.Ordinal))
        {
            await GeneratedAbiStreamingEvidenceRunner.SummarizeAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--layout-evidence", StringComparison.Ordinal))
        {
            await LayoutEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--jit-evidence", StringComparison.Ordinal))
        {
            await JitEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--buffer-writer-growth-evidence", StringComparison.Ordinal))
        {
            BufferWriterGrowthEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--flow-control-evidence", StringComparison.Ordinal))
        {
            await FlowControlEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--interceptor-attribution-evidence", StringComparison.Ordinal))
        {
            InterceptorAttributionEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--generated-string-growth-evidence", StringComparison.Ordinal))
        {
            GeneratedStringDtoGrowthEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--generated-mixed-growth-evidence", StringComparison.Ordinal))
        {
            GeneratedMixedDtoGrowthEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--generated-nested-growth-evidence", StringComparison.Ordinal))
        {
            GeneratedNestedDtoGrowthEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--generated-string-collection-growth-evidence", StringComparison.Ordinal))
        {
            GeneratedStringCollectionGrowthEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--generated-wrapper-growth-evidence", StringComparison.Ordinal))
        {
            GeneratedWrapperDtoGrowthEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--generated-recursive-allocation-evidence", StringComparison.Ordinal))
        {
            GeneratedRecursiveAllocationEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--send-credit-buffer-hold-evidence", StringComparison.Ordinal))
        {
            SendCreditBufferHoldEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--send-credit-fast-path-evidence", StringComparison.Ordinal))
        {
            SendCreditFastPathEvidenceRunner.Run();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--pre-credit-starvation-evidence", StringComparison.Ordinal))
        {
            await PreCreditStarvationEvidenceRunner.RunAsync();
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--pre-credit-starved-memory-evidence", StringComparison.Ordinal))
        {
            await PreCreditStarvedMemoryEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--pre-credit-concurrent-fast-evidence", StringComparison.Ordinal))
        {
            await PreCreditConcurrentFastConsumerEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--pre-credit-8way-attribution-evidence", StringComparison.Ordinal))
        {
            await PreCredit8WayAttributionEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--latency-recorder-evidence", StringComparison.Ordinal))
        {
            LatencyRecorderEvidenceRunner.Run(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--analyze-latency-recorder-baseline", StringComparison.Ordinal))
        {
            LatencyRecorderBaselineAnalyzer.Run(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--validate-performance-reports", StringComparison.Ordinal))
        {
            PerformanceReportValidationRunner.Run(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--send-pump-isolation-evidence", StringComparison.Ordinal))
        {
            await SendPumpIsolationEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--handshake-default-evidence", StringComparison.Ordinal))
        {
            await HandshakeDefaultEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--handshake-threat-evidence", StringComparison.Ordinal))
        {
            await HandshakeThreatEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--connection-admission-evidence", StringComparison.Ordinal))
        {
            await ConnectionAdmissionEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--pending-request-matrix-evidence", StringComparison.Ordinal))
        {
            await PendingRequestMatrixEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        if (args.Length > 0 && string.Equals(
            args[0], "--pending-request-segmentation-evidence", StringComparison.Ordinal))
        {
            await PendingRequestSegmentationEvidenceRunner.RunAsync(args[1..]);
            return;
        }
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
