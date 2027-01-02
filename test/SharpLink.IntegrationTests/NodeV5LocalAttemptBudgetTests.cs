using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task LocalClockCancellationPreventsInterceptorEntry([Matrix(false, true)] bool shutdown,
        [Matrix(false, true)] bool worker)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var signal = new CancellationTokenSource();
        var clock = new ParentSamplingClock();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), clock);
        var budget = new InterceptorBudget(deadline, clock, shutdown ? default : signal.Token, shutdown ? signal.Token : default);
        var pipeline = new NodePipeline([], true).Enter(false);
        var entered = false;
        try
        {
            // The clock returns a valid timestamp after cancelling this call.
            // RunAsync checks the local budget once inline and again on its worker.
            if (worker) clock.AfterSample = () => clock.AfterSample = signal.Cancel;
            else clock.AfterSample = signal.Cancel;
            Task Run() => budget.RunAsync<int>(() =>
            {
                entered = true;
                return new(42);
            }).AsTask().WaitAsync(guard.Token);

            if (shutdown)
                await ExpectAsync<SharpLinkException>(Run, e => e.Code == SharpLinkErrorCode.Unavailable);
            else
                await ExpectAsync<OperationCanceledException>(Run, e => e.CancellationToken == signal.Token);
        }
        finally
        {
            budget.Release(pipeline, false, null);
            await pipeline.Retire().WaitAsync(guard.Token);
        }
        Check(signal.IsCancellationRequested && !entered, "Cancellation during a local clock sample still ran the interceptor.");
    }

    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpiredPreparedCallDoesNotStartAnAttempt(bool stream)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var local = new ManualTimeProvider();
        var limit = TimeSpan.FromSeconds(5);
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(local))
            .UseLimits(new() { CallTimeout = limit })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<IPeerDeadlineCallback>();
        var preparing = proxy.PrepareAsync(limit, ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IPeerDeadlineCallback)).Contract, 0x1000001);
        await preparing.WaitAsync(ct);

        using (var samples = new FailureSamples())
        {
            // Unary has no deferred first pull. Consume the local budget just
            // after opening its logical span, before choosing the prepared route.
            using var observer = new ActivityListener
            {
                ShouldListenTo = source => source == NodeTelemetry.ActivitySource,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = activity =>
                {
                    if (!stream && activity.Kind == ActivityKind.Client && activity.OperationName == "rpc.call")
                        local.Advance(limit);
                }
            };
            ActivitySource.AddActivityListener(observer);
            await using var reader = stream ? proxy.Service.StreamAsync().GetAsyncEnumerator(ct) : null;
            if (stream) local.Advance(limit);
            Task call = reader == null ? proxy.Service.UnaryAsync().AsTask() : reader.MoveNextAsync().AsTask();
            await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
            Check(samples.Attempts.Length == 0, "An exhausted local budget created a physical attempt.");
            CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.DeadlineExceeded,
                "Prepare", "deadline", false, number: 0, submitted: false);
        }

        // The next logical call must still own the first request ID.
        var fresh = proxy.Service.UnaryAsync().AsTask();
        await wire.ReadAsync(4, 0, 1);
        await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I64(42)]);
        Check(await fresh.WaitAsync(ct) == 42 && peer.ReservedStreamBytes == 0,
            "A refused attempt left a pending request or retained credit.");
        peer.Abort();
    }
}
