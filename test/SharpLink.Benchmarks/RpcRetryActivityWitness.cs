using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

// Exclusively observe the existing recovered Retry case. Do not infer a cross-wire
// parent: the span relationship checked here is the local client call and its attempts.
internal sealed class RpcRetryActivityWitness : IDisposable
{
    internal const string Prefix = "tcp-unary-idempotent-retry-deadline-typed-meter-recovered-activity-";
    private static ActivitySource Client => SharpLinkTelemetry.ClientActivitySource;
    private static ActivitySource Server => SharpLinkTelemetry.ServerActivitySource;
    private readonly ActivityListener _listener;
    private readonly ActivitySamplingResult _decision;
    private readonly string _mode;
    private readonly long _contractId;
    private readonly long _methodId;
    private readonly Side _client = new();
    private readonly Side _attempt = new();
    private readonly Side _server = new();
    private int _invalid;
    private bool _disposed;

    internal static RpcRetryActivityWitness? Create(string profile) => profile switch
    {
        Prefix + "none" => new("none", ActivitySamplingResult.None),
        Prefix + "propagation" => new("propagation", ActivitySamplingResult.PropagationData),
        Prefix + "all-data" => new("all-data", ActivitySamplingResult.AllDataAndRecorded),
        _ => null
    };

    private RpcRetryActivityWitness(string mode, ActivitySamplingResult decision)
    {
        if (Client.HasListeners() || Server.HasListeners())
            throw new InvalidOperationException("Activity measurements require initially unobserved SharpLink sources.");
        _mode = mode;
        _decision = decision;
        var type = typeof(IRpcUnaryFeatureProbe);
        if (!SharpLinkAssemblyManifestLoader.TryLoad(type.Assembly, out var manifest).Succeeded)
            throw new InvalidOperationException("Missing generated Retry contract.");
        var contract = manifest!.Contracts.Single(c => c.ContractType == type);
        _contractId = contract.ContractId;
        _methodId = contract.Methods.Single(m => m.Name == nameof(IRpcUnaryFeatureProbe.RetryAsync)).MethodId;
        _listener = new ActivityListener
        {
            ShouldListenTo = static source => ReferenceEquals(source, Client) || ReferenceEquals(source, Server),
            Sample = (ref ActivityCreationOptions<ActivityContext> o) => Sample(o.Source, o.Name),
            SampleUsingParentId = (ref ActivityCreationOptions<string> o) => Sample(o.Source, o.Name),
            ActivityStarted = activity => Interlocked.Increment(ref Classify(activity.Source, activity.OperationName).Started),
            ActivityStopped = Stopped
        };
        ActivitySource.AddActivityListener(_listener);
    }

    internal bool IsAttached => !_disposed && Client.HasListeners() && Server.HasListeners();

    internal void DetachAndVerify()
    {
        Dispose();
        if (Client.HasListeners() || Server.HasListeners())
            throw new InvalidOperationException("Another SharpLink Activity listener was present.");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _listener.Dispose();
    }

    private Side Classify(ActivitySource source, string name)
    {
        if (name == "sharplink.rpc")
            return ReferenceEquals(source, Client) ? _client : _server;
        if (name != "sharplink.rpc.attempt" || !ReferenceEquals(source, Client))
            Interlocked.Increment(ref _invalid);
        return _attempt;
    }

    private ActivitySamplingResult Sample(ActivitySource source, string name)
    {
        Interlocked.Increment(ref Classify(source, name).Sampled);
        return _decision;
    }

    // Callback exceptions are isolated by the product. Record mismatches instead,
    // and count a Stop only after checking its evidence.
    private void Stopped(Activity activity)
    {
        var side = Classify(activity.Source, activity.OperationName);
        var attempt = ReferenceEquals(side, _attempt);
        var full = _decision == ActivitySamplingResult.AllDataAndRecorded;
        var error = activity.Status == ActivityStatusCode.Error;
        var contract = activity.GetTagItem("rpc.sharplink.contract_id");
        var method = activity.GetTagItem("rpc.sharplink.method_id");
        var number = activity.GetTagItem("rpc.sharplink.attempt");
        if (error)
            Interlocked.Increment(ref side.Errors);
        if (contract is long c && c == _contractId && method is long m && m == _methodId)
            Interlocked.Increment(ref side.IdentityTags);
        if (attempt && activity.Parent is { OperationName: "sharplink.rpc" } parent &&
            ReferenceEquals(parent.Source, Client) && parent.TraceId != default &&
            parent.TraceId == activity.TraceId && parent.SpanId != default && parent.SpanId == activity.ParentSpanId)
            Interlocked.Increment(ref side.LinkedAttempts);
        if (activity.Kind != (ReferenceEquals(side, _server) ? ActivityKind.Server : ActivityKind.Client) ||
            activity.IsAllDataRequested != full || activity.Recorded != full ||
            (!full && (contract is not null || method is not null)) ||
            (full && attempt ? number is not int n || n != (error ? 1 : 2) : number is not null) ||
            (error ? activity.StatusDescription != nameof(SharpLinkErrorCode.Unavailable) : activity.Status != ActivityStatusCode.Ok))
            Interlocked.Increment(ref _invalid);
        Interlocked.Increment(ref side.Stopped);
    }

    internal RpcRetryActivityReceipt Capture() =>
        new(_mode, _client.Read(), _attempt.Read(), _server.Read(), Volatile.Read(ref _invalid));

    internal RpcRetryActivityReceipt VerifyWindow(RpcRetryActivityReceipt before, int logical)
    {
        var end = Capture();
        var receipt = new RpcRetryActivityReceipt(_mode, end.Client.Since(before.Client),
            end.Attempt.Since(before.Attempt), end.Server.Since(before.Server), end.Invalid);
        if (!IsAttached || receipt.Invalid != 0 ||
            receipt.Client != Expected(logical, 0, false) ||
            receipt.Attempt != Expected(2 * logical, logical, true) ||
            receipt.Server != Expected(2 * logical, logical, false))
            throw new InvalidOperationException("Unexpected recovered Retry Activity evidence: " + receipt);
        return receipt;

        RpcRetryActivityCounts Expected(int n, int errors, bool attempts) => _decision == ActivitySamplingResult.None
            ? new(n, 0, 0, 0, 0, 0)
            : new(n, n, n, errors, _decision == ActivitySamplingResult.AllDataAndRecorded ? n : 0, attempts ? n : 0);
    }

    private sealed class Side
    {
        internal int Sampled;
        internal int Started;
        internal int Stopped;
        internal int Errors;
        internal int IdentityTags;
        internal int LinkedAttempts;

        internal RpcRetryActivityCounts Read() => new(Volatile.Read(ref Sampled), Volatile.Read(ref Started),
            Volatile.Read(ref Stopped), Volatile.Read(ref Errors), Volatile.Read(ref IdentityTags),
            Volatile.Read(ref LinkedAttempts));
    }
}

internal readonly record struct RpcRetryActivityCounts(int Sampled, int Started, int Stopped, int Errors,
    int IdentityTags, int LinkedAttempts)
{
    internal RpcRetryActivityCounts Since(RpcRetryActivityCounts start) => new(Sampled - start.Sampled,
        Started - start.Started, Stopped - start.Stopped, Errors - start.Errors,
        IdentityTags - start.IdentityTags, LinkedAttempts - start.LinkedAttempts);
}

internal readonly record struct RpcRetryActivityReceipt(string Mode, RpcRetryActivityCounts Client,
    RpcRetryActivityCounts Attempt, RpcRetryActivityCounts Server, int Invalid);
