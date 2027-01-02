using System.Collections.Concurrent;
using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class FailureSamples : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly ConcurrentQueue<Activity> _spans = new();

        internal FailureSamples(Action<Activity>? stopped = null)
        {
            var source = NodeTelemetry.ActivitySource;
            _listener = new ActivityListener
            {
                ShouldListenTo = candidate => candidate == source,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.Kind != ActivityKind.Client) return;
                    stopped?.Invoke(activity);
                    _spans.Enqueue(activity);
                }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        internal Activity[] Calls => _spans.Where(span => span.OperationName == "rpc.call").ToArray();
        internal Activity[] Attempts => _spans.Where(span => span.OperationName == "rpc.attempt").ToArray();
        public void Dispose() => _listener.Dispose();
    }

    internal static void CheckFailureEvent(Activity span, SharpLinkErrorCode code, string stage,
        string source, bool unknown, int detail = 0, int number = 1, bool submitted = true, string? alternateStage = null)
    {
        var fields = span.Events.Single(item => item.Name == "rpc.failure").Tags.ToDictionary(p => p.Key, p => p.Value);
        Check(fields.Count == 7 && Equals(fields["code"], (int)code) && Equals(fields["detail_code"], detail) &&
            (Equals(fields["stage"], stage) || alternateStage != null && Equals(fields["stage"], alternateStage)) &&
            Equals(fields["source"], source) && Equals(fields["attempt"], number) &&
            Equals(fields["submitted"], submitted) && Equals(fields["outcome_unknown"], unknown),
            $"Unexpected failure on {span.OperationName}: {string.Join(", ", fields)}");
    }

    [Test]
    [NotInParallel]
    public void SampledAttemptsReuseOnlyTheirOwnLogicalProgress()
    {
        using var samples = new FailureSamples();
        var logical = NodeTelemetry.Begin(false, default)!;
        var sampled = NodeTelemetry.Begin(false, default, attempt: true, shared: logical.Failure)!;
        Check(logical.Failure != null && ReferenceEquals(sampled.Failure, logical.Failure),
            "A sampled attempt allocated another progress tracker.");
        sampled.Complete();
        var independent = NodeTelemetry.Begin(false, default, attempt: true)!;
        Check(independent.Failure != null && !ReferenceEquals(independent.Failure, logical.Failure),
            "An independently sampled attempt requires a separate tracker.");
        independent.Complete();
        logical.Complete();
        Check(samples.Attempts.Length == 2 && samples.Calls.Length == 1, "An activity was lost.");
    }

    [Test]
    [NotInParallel]
    public void SampledFailuresDoNotAttachInvocationStateToSharedExceptions()
    {
        using var samples = new FailureSamples();
        var shared = new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, ushort.MaxValue, "private");
        shared.Data["original"] = true;
        var first = NodeTelemetry.Begin(false, default)!;
        first.Failure!.Stage(RpcFailureStage.Encode);
        var second = NodeTelemetry.Begin(false, default)!;
        second.Failure!.StartAttempt(1);
        second.Failure.Queue(new SubmittedRequest());
        second.Failure.UploadFailed(shared);
        second.Failure.FinishAttempt(shared);
        second.Complete(shared);
        first.Complete(shared);
        Check(shared.Data.Count == 1 && shared.Data["original"] is true, "The shared exception was mutated.");
        var calls = samples.Calls;
        Check(calls.Length == 2, "Lost a logical failure.");
        CheckFailureEvent(calls[0], shared.Code, "Upload", "application", true, ushort.MaxValue);
        CheckFailureEvent(calls[1], shared.Code, "Encode", "framework", false, ushort.MaxValue, 0, false);
    }

    [Test]
    [NotInParallel]
    [Arguments(SharpLinkErrorCode.AuthorizationDenied)]
    [Arguments(SharpLinkErrorCode.DeadlineExceeded)]
    public async Task SharedRemoteBindingFailureDoesNotStartAnAttempt(SharpLinkErrorCode status)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        using var samples = new FailureSamples();
        var first = peer.GetProxy<INodeV5Counter>().Add(1, ct).AsTask();
        (await wire.ReadAsync(2, 0, 1)).End(WireView(contract.ContractId, contract.Methods.ToArray()));
        var second = peer.GetProxy<INodeV5Counter>().Add(2, ct).AsTask();
        await wire.WriteAsync(3, 0, 1, PeerFrame.Result(new SharpLinkException(status, 321, "private")));
        foreach (var call in new[] { first, second })
            await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct),
                error => error.Code == status && error.DetailCode == 321 && error.Data.Count == 0);
        Check(samples.Attempts.Length == 0 && samples.Calls.Length == 2, "A binding started a business attempt.");
        foreach (var span in samples.Calls)
            CheckFailureEvent(span, status, "Prepare", "remote", false, 321, 0, false);
        peer.Abort();
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SubmittedRequestsKeepThePeerRejectionThatWonTheTerminal(bool notification)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(notification ? typeof(IEmitV5) : typeof(INodeV5Counter)).Contract;
        using var samples = new FailureSamples();
        Task pending = notification ? peer.GetProxy<IEmitV5>().PostAsync(new Counter(1).Count(1, ct), ct).AsTask()
            : peer.GetProxy<INodeV5Counter>().Add(41, ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await wire.ReadAsync(4, 0, 1);
        if (notification)
        {
            // The upload cannot send without credit. Its subsequent cancellation
            // must not hide the rejection that stopped it.
            await wire.WriteAsync(5, 0, 1, PeerFrame.Result(new SharpLinkException(
                SharpLinkErrorCode.AuthorizationDenied, 321, "private")));
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.AuthorizationDenied && e.DetailCode == 321);
            foreach (var span in new[] { samples.Calls.Single(), samples.Attempts.Single() })
                CheckFailureEvent(span, SharpLinkErrorCode.AuthorizationDenied, "RemoteReply", "remote", false, 321);
        }
        else
        {
            await wire.WriteAsync(10, 0, 0, I64(0));
            await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => !e.OutcomeUnknown);
            foreach (var span in new[] { samples.Calls.Single(), samples.Attempts.Single() })
                CheckFailureEvent(span, SharpLinkErrorCode.Unavailable, "Admission", "transport", false);
        }
        peer.Abort();
    }

    [Test]
    [NotInParallel]
    public async Task OutboundInterceptorFailureAfterNextKeepsTheAcknowledgedAttempt()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-interceptor-failure-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        var fault = new InvalidOperationException("Private interceptor failure.");
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>(
            async (value, _, next) =>
            {
                Check(await next.InvokeAsync(value) == 42, "Unexpected response.");
                throw fault;
            })], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<INodeV5Counter>();
        using var samples = new FailureSamples();
        await ExpectAsync<InvalidOperationException>(() => proxy.Add(40, ct).AsTask(), e => ReferenceEquals(e, fault));
        CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Internal, "Interceptor", "application", false);
        Check(!samples.Attempts.Single().Events.Any(item => item.Name == "rpc.failure"),
            "An interceptor failure changed the acknowledged attempt.");
    }

    [Test]
    [NotInParallel]
    public void NestedUploadRejectionCannotSettleTheOuterRequest()
    {
        using var samples = new FailureSamples();
        var scope = NodeTelemetry.Begin(false, default)!;
        var progress = scope.Failure!;
        progress.StartAttempt(1);
        progress.Queue(new SubmittedRequest());
        var nested = new RpcDeliveryException(new SubmittedRequest());
        progress.UploadFailed(nested);
        progress.FinishAttempt(nested);
        scope.Complete(nested);
        CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Unavailable, "Upload", "transport", true);
    }

    private sealed class SubmittedRequest : IRequestProgress
    {
        public bool Submitted => true;
        public bool Flushed => true;
    }
}
