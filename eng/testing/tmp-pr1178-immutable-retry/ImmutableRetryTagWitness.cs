using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IImmutableRetryTags : IService
{
    [NonCancellable]
    [Idempotent]
    ValueTask<int> CallAsync(int value);
}

internal sealed class ImmutableRetryTagService : IImmutableRetryTags
{
    internal int Attempts;
    public ValueTask<int> CallAsync(int value)
    {
        if (Interlocked.Increment(ref Attempts) == 1)
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "physical first attempt rejected");
        return ValueTask.FromResult(value + 1);
    }
}

internal sealed class ImmutableRetryTagExceptionMapper : IRpcExceptionMapper
{
    public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        => exception as SharpLinkException ??
           new SharpLinkException(SharpLinkErrorCode.Internal, "unexpected fixture error", exception);
}

internal static class ImmutableRetryTagWitness
{
    private const string Contract = "rpc.sharplink.contract_id";
    private const string Method = "rpc.sharplink.method_id";
    private const string Attempt = "rpc.sharplink.attempt";
    internal static async Task Run()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var implementation = new ImmutableRetryTagService();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseExceptionMapper(new ImmutableRetryTagExceptionMapper())
            .ReplaceService<IImmutableRetryTags>(implementation);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(guard.Token);
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableRequestTimeout().UseRetry(options =>
            {
                options.MaxAttempts = 2;
                options.InitialBackoff = TimeSpan.Zero;
                options.MaxBackoff = TimeSpan.Zero;
                options.JitterRatio = 0;
            }).Build();
        await client.ConnectAsync(guard.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<IImmutableRetryTags>(client, guard.Token);
        var activitySource = SharpLinkTelemetry.ClientActivitySource;
        if (activitySource.HasListeners()) throw new InvalidOperationException("uncontrolled listener");
        object? expectedContract = null;
        object? expectedMethod = null;
        var attempts = 0;
        var logicalStops = 0;
        var failed = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, activitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = started =>
            {
                // Snapshot inside the first Attempt start, after the logical span's own tags have been installed.
                if (started.OperationName != "sharplink.rpc.attempt" || expectedContract is not null) return;
                expectedContract = started.Parent?.GetTagItem(Contract);
                expectedMethod = started.Parent?.GetTagItem(Method);
            },
            ActivityStopped = stopped =>
            {
                if (stopped.OperationName == "sharplink.rpc") { Interlocked.Increment(ref logicalStops); return; }
                if (stopped.OperationName != "sharplink.rpc.attempt") return;
                var sequence = Interlocked.Increment(ref attempts);
                var parent = stopped.Parent;
                if (!stopped.IsAllDataRequested || parent?.OperationName != "sharplink.rpc" ||
                    expectedContract is not long || expectedMethod is not long ||
                    !ReferenceEquals(stopped.GetTagItem(Contract), expectedContract) ||
                    !ReferenceEquals(stopped.GetTagItem(Method), expectedMethod) ||
                    stopped.GetTagItem(Attempt) is not int ordinal || ordinal != sequence)
                {
                    Interlocked.Increment(ref failed);
                    return;
                }
                if (sequence == 1)
                {
                    parent.SetTag(Contract, long.MinValue);
                    parent.SetTag(Method, long.MaxValue);
                }
                else if (parent.GetTagItem(Contract) is not long modifiedContract || modifiedContract != long.MinValue ||
                         parent.GetTagItem(Method) is not long modifiedMethod || modifiedMethod != long.MaxValue)
                {
                    Interlocked.Increment(ref failed);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        var result = await service.CallAsync(41).AsTask().WaitAsync(guard.Token);
        if (result != 42 || implementation.Attempts != 2 || attempts != 2 || logicalStops != 1 || failed != 0)
            throw new InvalidOperationException($"result={result}, serverAttempts={implementation.Attempts}, observedAttempts={attempts}, logicalStops={logicalStops}, tagOrOrdinalFailures={failed}");
        Console.WriteLine("IMMUTABLE_RETRY_WITNESS serverAttempts=2 observedAttempts=2 logicalStops=1 tagReuse=2 faults=0");
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(3));
    }
}
