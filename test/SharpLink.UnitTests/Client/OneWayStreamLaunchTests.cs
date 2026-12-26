using System.Reflection;
using System.Text.Json;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

[NotInParallel]
public sealed class OneWayStreamLaunchTests
{
    private static readonly RpcMethodDescriptor Method = new(
        ContractId: 1, MethodId: 296, Kind: RpcMethodKind.OneWay,
        HasResponsePayload: false, HasClientStreams: true,
        HasMethodTimeout: false, MethodTimeout: null, ClientStreamCount: 1);

    [Test]
    public async Task ReadyFaultAndPendingWriteKeepTransportSourcesPrivate()
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);
        await client.ConnectAsync();
        var connection = GetConnection(client);
        var prepared = await transport.Connection.PrepareInvocationRouteAsync(connection, Method.ContractId);
        var logical = (ISharpLinkClientDrainInspector)client;
        var owner = typeof(ValueTask).GetField("_obj", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var failure = new InvalidOperationException("writer failed inline");
        var first = new WriteProbe(Task.FromException(failure));
        var fault = Launch(client, prepared, first);
        Ensure(fault.IsFaulted && owner.GetValue(fault) is Task && logical.ActiveCallCount == 0,
            "an inline fault must leave no transport source or logical reservation with the caller");

        // Keep the first result unconsumed while another call of the same closed type suspends.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new WriteProbe(release.Task);
        var pending = Launch(client, prepared, second);
        try
        {
            Ensure(!pending.IsCompleted && owner.GetValue(pending) is Task && logical.ActiveCallCount == 1,
                "the pending caller must hold only the logical observer");
            Ensure(first.Token.IsCancellationRequested && second.Token.CanBeCanceled &&
                !second.Token.IsCancellationRequested && first.Token != second.Token,
                "writer cancellation belongs to one request");
            try
            {
                await fault;
                throw new InvalidOperationException("the first writer lost its fault");
            }
            catch (InvalidOperationException exception) when (ReferenceEquals(exception, failure)) { }
            Ensure(!pending.IsCompleted && connection.PendingCalls.ActiveInputProducerCount == 1,
                "reading the old fault changed the live producer");
        }
        finally
        {
            release.TrySetResult();
        }
        await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(logical.ActiveCallCount == 0 && connection.PendingCalls.ActiveInputProducerCount == 0 &&
            connection.PendingCalls.ActiveCount == 0, "the completed writer leaked call ownership");
    }

    // Opt-in paired evidence. Count only synchronous caller-thread allocations through
    // return from InvokeOneWay. No stream item, gate release or asynchronous flush
    // is measured. Compare each series with the same probe on the baseline revision.
    [Test]
    public async Task MeasureReadyAndSuspendedLaunchAllocations()
    {
        var output = Environment.GetEnvironmentVariable("SHARPLINK_ONEWAY_LAUNCH_EVIDENCE_OUTPUT");
        if (string.IsNullOrWhiteSpace(output))
            return;

        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);
        await client.ConnectAsync();
        var connection = GetConnection(client);
        var prepared = await transport.Connection.PrepareInvocationRouteAsync(connection, Method.ContractId);
        const int warmupPairs = 128;
        const int pairsPerRepeat = 512;
        var ready = new double[3];
        var suspended = new double[3];
        for (var repeat = -1; repeat < ready.Length; repeat++)
        {
            var pairs = repeat < 0 ? warmupPairs : pairsPerRepeat;
            for (var index = 0; index < pairs * 2; index++)
            {
                var gate = index % 2 == 0 ? null : new TaskCompletionSource();
                var writer = new WriteProbe(gate?.Task ?? Task.CompletedTask);
                var before = GC.GetAllocatedBytesForCurrentThread();
                var call = Launch(client, prepared, writer);
                var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                var completed = call.IsCompleted;
                gate?.TrySetResult();
                await call.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Ensure(completed == (gate is null) && writer.Token.CanBeCanceled, "unexpected launch shape");
                await transport.Connection.WaitForSentFrame(ContractBindingWire.OneWayInputRequest)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if (repeat >= 0)
                    (gate is null ? ready : suspended)[repeat] += bytes / (double)pairs;
            }
        }
        Ensure(connection.PendingCalls.ActiveCount == 0 && connection.PendingCalls.ActiveInputProducerCount == 0,
            "allocation probe retained pending calls");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            revision = Environment.GetEnvironmentVariable("SHARPLINK_ONEWAY_LAUNCH_EVIDENCE_SHA"),
            warmupPairs,
            pairsPerRepeat,
            readyBytesPerLaunch = ready,
            suspendedBytesPerLaunch = suspended
        }));
    }

    private static ValueTask Launch(SharpLinkClient client, SharpLinkClient.PreparedBindingSite prepared, WriteProbe probe)
        => client.InvokeOneWay(Method, default(RpcEmptyRequest), RpcEmptyRequestCodec.Instance,
            new Writer(probe), metadata: null, default, prepared, oneWayPath: SharpLinkClient.StaticOneWayPath.SingleInput);

    private static ClientConnection GetConnection(SharpLinkClient client)
        => ((ClientConnection[])typeof(SharpLinkClient).GetField(
            "_readyConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!)[0];

    private sealed class WriteProbe(Task completion)
    {
        internal Task Completion { get; } = completion;
        internal CancellationToken Token;
    }

    private readonly struct Writer(WriteProbe probe) : IRpcClientStreamWriter
    {
        public ValueTask WriteAsync(IRpcClientStreamSink sink, long requestId, CancellationToken cancellationToken)
        {
            probe.Token = cancellationToken;
            return new ValueTask(probe.Completion);
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
