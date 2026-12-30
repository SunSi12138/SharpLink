using System.Reflection;
using System.Runtime.Loader;

[assembly: RpcCodec(typeof(SharpLink.IntegrationTests.DirectionalCreditValue), typeof(SharpLink.IntegrationTests.DirectionalCreditCodec))]

namespace SharpLink.IntegrationTests;

public sealed class DirectionalCreditIntegrationTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int ItemWindow = sizeof(int);
    private const int ConnectionWindow = 16 * 1024 * 1024;
    private const int UploadItems = 4;
    private const int DownloadItems = 3;

    [Test]
    public async Task SizedDuplexUploadKeepsItsIndependentCreditAcrossHalfCloseAndTermination()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        var scenarios = new[] { new Scenario(), new Scenario(), new Scenario(EarlyOutput: true), new Scenario() };
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseRuntime(options => options.FlowControl.StreamReceiveWindowBytes = ItemWindow);
        builder.ReplaceService<IStaticDuplexCreditProbe>(new ProbeService(scenarios));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRuntime(options => options.FlowControl.StreamReceiveWindowBytes = ItemWindow)
            .DisableRequestTimeout().Build();
        await client.ConnectAsync(ct);
        var proxy = client.CreateProxy<IStaticDuplexCreditProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var clientConnection))
            throw new InvalidOperationException("Missing original client connection.");

        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", PrivateInstance)!.GetValue(server)!;
        var serverConnection = registry.SnapshotActive().Single();
        var clientSession = clientConnection.Session;
        var serverSession = serverConnection.Session;
        var clientFlow = FlowOf(clientSession);
        var serverFlow = FlowOf(serverSession);

        for (var index = 0; index < scenarios.Length; index++)
        {
            var scenario = scenarios[index];
            var input = new Upload();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using (var output = proxy.Service.ExchangeAsync(index, input.Items(), cancel.Token)
                .GetAsyncEnumerator(cancel.Token))
            {
                try
                {
                    Require(await output.MoveNextAsync() && output.Current.Number == 100, "Missing first output.");
                    var up = await FindWaiterAsync(clientFlow, ct);
                    Require(up.Direction == 1 && up.Owner.GetType().Name == "SizedCreditWaiter",
                        "Expected the generated duplex upload to use the bounded sized-credit slot.");
                    Require(NoBudgetWait(clientSession), "The upload waited on staged serialization budget.");
                    if (scenario.EarlyOutput)
                    {
                        scenario.Proceed.TrySetResult();
                        Require(!await output.MoveNextAsync(), "Expected the peer's early EOF.");
                    }
                    else
                    {
                        // The first read returns four bytes asynchronously. Wait for the producer
                        // to advance past item 1 so the waiter we capture necessarily belongs to item 2.
                        await scenario.LastOutputOffered.Task.WaitAsync(ct);
                        var down = await FindWaiterAsync(serverFlow, ct);
                        Require(down.Owner.GetType().Name == "SizedCreditWaiter" &&
                            down.Direction == 0 && up.Request == down.Request && NoBudgetWait(serverSession)
                            && ReferenceEquals(FirstWaiter(clientFlow)?.Owner, up.Owner),
                            "Both directions must be independently wire-credit blocked on the same call.");
                        if (index == 1)
                        {
                            cancel.Cancel();
                            try
                            {
                                await output.MoveNextAsync();
                                throw new InvalidOperationException("The cancelled duplex read still completed normally.");
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                        }
                        else
                        {
                            scenario.Proceed.TrySetResult();
                            await scenario.UploadEof.Task.WaitAsync(ct);
                            Require(Volatile.Read(ref input.Exits) == 1 &&
                                ReferenceEquals(FirstWaiter(serverFlow)?.Owner, down.Owner),
                                "Upload EOF retired or changed the separately credit-blocked output.");
                            for (var item = 1; item < DownloadItems; item++)
                                Require(await output.MoveNextAsync() && output.Current.Number == 100 + item,
                                    "Output lost order after the upload half-closed.");
                            Require(!await output.MoveNextAsync(), "Extra output after EOF.");
                        }
                    }
                }
                finally
                {
                    scenario.Proceed.TrySetResult();
                }
            }

            await scenario.OutputExit.Task.WaitAsync(ct);
            await UntilAsync(() =>
                selector.TryGetConnection(out var current) && ReferenceEquals(current, clientConnection) &&
                ReferenceEquals(registry.SnapshotActive().SingleOrDefault(), serverConnection) &&
                clientConnection.ActiveCallCount == 0 && clientConnection.PendingCalls.ActiveCount == 0 &&
                clientConnection.PendingCalls.ActiveInputProducerCount == 0 && serverConnection.ActiveCalls == 0 &&
                serverConnection.CallCancellations.Count == 0 && serverConnection.PreparedBindings.Snapshot().Users == 0 &&
                WholeCredit(clientSession, clientFlow) && WholeCredit(serverSession, serverFlow), ct);
            Require(input.Exits == 1, "An early EOF or cancellation did not retire its original input once.");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SizedServerOutputReusesStaticCreditButKeepsRuntimeRegisteredWaiter(bool dynamicRegistration)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        var assembly = typeof(IStaticSizedOutputCreditProbe).Assembly;
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(assembly, out var manifest);
        Require(loaded.Succeeded && AssemblyLoadContext.GetLoadContext(assembly) == AssemblyLoadContext.Default,
            "Both variants must use the same noncollectible generated contract and codec.");

        var source = new FixedGeneratedManifestSource([manifest!]);
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseGeneratedManifestSource(dynamicRegistration ? FixedGeneratedManifestSource.Empty : source)
            .DisableAutomaticServiceRegistration().UseRuntime(ConfigureCredit);
        if (!dynamicRegistration)
            builder.ReplaceService<IStaticSizedOutputCreditProbe>(new StaticSizedOutputCreditProbe());
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        if (dynamicRegistration)
        {
            var registration = server.RegisterAssembly(assembly);
            Require(registration.Succeeded, $"Runtime registration failed: {registration.Error}");
        }

        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseGeneratedManifestSource(source).UseRuntime(ConfigureCredit).DisableRequestTimeout().Build();
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var proxy = client.CreateProxy<IStaticSizedOutputCreditProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);

        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var clientConnection))
            throw new InvalidOperationException("Missing original client connection.");
        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", PrivateInstance)!.GetValue(server)!;
        var serverConnection = registry.SnapshotActive().Single();
        var clientSession = clientConnection.Session;
        var serverSession = serverConnection.Session;
        var clientFlow = FlowOf(clientSession);
        var serverFlow = FlowOf(serverSession);
        await using (var reader = proxy.Service.ReadAsync(ct).GetAsyncEnumerator(ct))
        {
            Require(await reader.MoveNextAsync() && reader.Current.Number == 0, "Missing first output.");
            var wait = await FindWaiterAsync(serverFlow, ct);
            Require(wait.Direction == 0 && wait.Request == serverConnection.LastAcceptedRequestId &&
                serverFlow.SendConnectionCredit == ConnectionWindow - ItemWindow && NoBudgetWait(serverSession),
                "Expected four bytes of wire debt on the original server output.");
            var captured = serverConnection.CallCancellations.TryCapture(wait.Request,
                static (id, state) => state.CaptureLease(id), out var owner) && owner.TryAcquire();
            Require(captured, "The stalled output must still hold its original call lease.");
            try
            {
                Require(owner.State.HasDynamicExecutionLease == dynamicRegistration,
                    "Runtime registration must retain the actual dynamic execution lease.");
                var expected = dynamicRegistration ? "CreditWaiter" : "SizedCreditWaiter";
                Require(wait.Owner.GetType().Name == expected,
                    $"Expected {expected} on the original output; got {wait.Owner.GetType().Name}.");
            }
            finally { owner.ReleaseUse(); }

            for (var item = 1; item < 8; item++)
                Require(await reader.MoveNextAsync() && reader.Current.Number == item, "Lost or reordered output.");
            Require(!await reader.MoveNextAsync(), "Extra output after the peer's EOF.");
        }

        await UntilAsync(() => selector.TryGetConnection(out var current) && ReferenceEquals(current, clientConnection) &&
            ReferenceEquals(registry.SnapshotActive().SingleOrDefault(), serverConnection) &&
            clientConnection.ActiveCallCount == 0 && serverConnection.ActiveCalls == 0 &&
            serverConnection.CallCancellations.Count == 0 && serverConnection.PreparedBindings.Snapshot().Users == 0 &&
            WholeCredit(clientSession, clientFlow) && WholeCredit(serverSession, serverFlow), ct);

        static void ConfigureCredit(SharpLinkRuntimeOptions options)
            => options.FlowControl.StreamReceiveWindowBytes = ItemWindow;
    }

    [Test]
    public async Task NamedInputsRetireTheRightDirectionWithoutUnblockingOrRetiringTheLeft()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = budget.Token;
        NamedScenario[] scenarios = [new(), new(CancelLeft: true), new()];
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseRuntime(options => options.FlowControl.StreamReceiveWindowBytes = ItemWindow);
        builder.ReplaceService<INamedSizedInputCreditProbe>(new NamedInputService(scenarios));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRuntime(options => options.FlowControl.StreamReceiveWindowBytes = ItemWindow)
            .DisableRequestTimeout().Build();
        await client.ConnectAsync(ct);
        var proxy = client.CreateProxy<INamedSizedInputCreditProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var clientConnection))
            throw new InvalidOperationException("Missing original named-input connection.");
        var registry = (ServerConnectionRegistry)typeof(SharpLinkServer)
            .GetField("_connectionRegistry", PrivateInstance)!.GetValue(server)!;
        var serverConnection = registry.SnapshotActive().Single();
        var clientSession = clientConnection.Session;
        var serverSession = serverConnection.Session;
        var clientFlow = FlowOf(clientSession);
        var serverFlow = FlowOf(serverSession);

        for (var index = 0; index < scenarios.Length; index++)
        {
            var scenario = scenarios[index];
            var left = new Upload();
            var right = new Upload(first: 100);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var call = proxy.Service.UploadAsync(index, left.Items(), right.Items(), cancel.Token).AsTask();
            try
            {
                List<Waiter> both = [];
                await UntilAsync(() => (both = ReadWaiting(clientFlow)).Count == 2, ct);
                var pendingLeft = both.Single(w => w.Direction == 1);
                var pendingRight = both.Single(w => w.Direction == 2);
                Require(pendingLeft.Request == pendingRight.Request &&
                    !ReferenceEquals(pendingLeft.Owner, pendingRight.Owner) &&
                    both.All(w => w.Owner.GetType().Name == "SizedCreditWaiter") &&
                    clientFlow.SendConnectionCredit == ConnectionWindow - 2 * ItemWindow && NoBudgetWait(clientSession),
                    "Both named directions must concurrently own distinct sized wire-credit waits.");

                scenario.ReadRight.TrySetResult();
                await scenario.RightEof.Task.WaitAsync(ct);
                var pending = ReadWaiting(clientFlow).SingleOrDefault();
                Require(right.Exits == 1 && left.Exits == 0 && !call.IsCompleted &&
                    pending?.Direction == 1 && ReferenceEquals(pending.Owner, pendingLeft.Owner),
                    "The right EOF changed or retired the still-blocked left direction.");

                if (scenario.CancelLeft)
                {
                    cancel.Cancel();
                    try
                    {
                        await call;
                        throw new InvalidOperationException("The left credit wait survived the caller's cancellation.");
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
                else
                {
                    scenario.ReadLeft.TrySetResult();
                    Require(await call == 2 * UploadItems, "The original named inputs did not reach both EOFs.");
                }
            }
            finally
            {
                scenario.ReadLeft.TrySetResult();
                scenario.ReadRight.TrySetResult();
            }

            await UntilAsync(() => selector.TryGetConnection(out var current) && ReferenceEquals(current, clientConnection) &&
                ReferenceEquals(registry.SnapshotActive().SingleOrDefault(), serverConnection) &&
                clientConnection.ActiveCallCount == 0 && clientConnection.PendingCalls.ActiveCount == 0 &&
                clientConnection.PendingCalls.ActiveInputProducerCount == 0 && serverConnection.ActiveCalls == 0 &&
                serverConnection.CallCancellations.Count == 0 && serverConnection.PreparedBindings.Snapshot().Users == 0 &&
                WholeCredit(clientSession, clientFlow) && WholeCredit(serverSession, serverFlow), ct);
            Require(left.Exits == 1 && right.Exits == 1, "Named producers did not retire exactly once.");
        }
    }

    private sealed record NamedScenario(bool CancelLeft = false)
    {
        internal TaskCompletionSource ReadLeft { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReadRight { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RightEof { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class NamedInputService(NamedScenario[] scenarios) : INamedSizedInputCreditProbe
    {
        public async ValueTask<int> UploadAsync(int index, IAsyncEnumerable<DirectionalCreditValue> left,
            IAsyncEnumerable<DirectionalCreditValue> right, CancellationToken ct)
        {
            var scenario = scenarios[index];
            var leftRead = ReadNamedAsync(left, 0, scenario.ReadLeft.Task, null, ct);
            var rightRead = ReadNamedAsync(right, 100, scenario.ReadRight.Task, scenario.RightEof, ct);
            var counts = await Task.WhenAll(leftRead, rightRead);
            return counts[0] + counts[1];
        }

        private static async Task<int> ReadNamedAsync(IAsyncEnumerable<DirectionalCreditValue> source,
            int first, Task go, TaskCompletionSource? eof, CancellationToken ct)
        {
            await go.WaitAsync(ct);
            var count = 0;
            await foreach (var item in source.WithCancellation(ct))
                Require(item.Number == first + count++ && count <= UploadItems, "Named payload jumped directions or order.");
            Require(count == UploadItems, "Named input reached EOF early.");
            eof?.TrySetResult();
            return count;
        }
    }

    internal static StreamFlowController FlowOf(RpcSession session, int window = ItemWindow)
    {
        Require(session.IsPlainTcp && session.CompressionProfile is null &&
            session.NegotiatedOptions?.StreamReceiveWindowBytes == window &&
            session.NegotiatedOptions?.ConnectionReceiveWindowBytes == ConnectionWindow, "Unexpected TCP credit configuration.");
        return ((RpcSessionProtocolState)typeof(RpcSession).GetField("_protocolState", PrivateInstance)!
            .GetValue(session)!).FlowController!;
    }

    private static Waiter? FirstWaiter(StreamFlowController flow) => ReadWaiting(flow).FirstOrDefault();

    internal static List<Waiter> ReadWaiting(StreamFlowController flow)
    {
        var gate = (Lock)typeof(StreamFlowController).GetField("_gate", PrivateInstance)!.GetValue(flow)!;
        using var hold = gate.EnterScope();
        var queue = typeof(StreamFlowController).GetField("_waiters", PrivateInstance)!.GetValue(flow)!;
        var waiting = new List<Waiter>();
        for (var owner = queue.GetType().GetProperty("First")!.GetValue(queue); owner is not null;)
        {
            var ownerType = owner.GetType();
            var key = ownerType.GetProperty("Key")!.GetValue(owner)!;
            var keyType = key.GetType();
            waiting.Add(new((long)keyType.GetProperty("RequestId")!.GetValue(key)!,
                (ushort)keyType.GetProperty("StreamId")!.GetValue(key)!, owner));
            owner = ownerType.GetField("Next")!.GetValue(owner);
        }
        return waiting;
    }

    private static async Task<Waiter> FindWaiterAsync(StreamFlowController flow, CancellationToken ct)
    {
        Waiter? result = null;
        await UntilAsync(() => (result = FirstWaiter(flow)) is not null, ct);
        return result!;
    }

    private static bool NoBudgetWait(RpcSession session)
        => session.PreCreditSerializedWaiterCount == 0 && session.PreCreditSerializedBytes == 0;

    internal static bool WholeCredit(RpcSession session, StreamFlowController flow)
        => session.HasPendingSendPumpIdleWait && session.QueuedSendBytes == 0 && session.StreamManager.ActiveStreamCount == 0 &&
            flow.RetainedSendStreamCount == 0 && flow.RetainedReceiveStreamCount == 0 &&
            flow.PendingSendCreditWaiterCount == 0 && flow.SendConnectionCredit == ConnectionWindow &&
            Volatile.Read(ref ReceiveCredit(flow)) == ConnectionWindow && NoBudgetWait(session);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_receiveConnectionCredit")]
    private static extern ref long ReceiveCredit(StreamFlowController flow);

    internal static async Task UntilAsync(Func<bool> ready, CancellationToken ct)
    {
        while (!ready())
            await Task.Delay(1, ct);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    internal sealed record Waiter(long Request, ushort Direction, object Owner);
    private sealed record Scenario(bool EarlyOutput = false)
    {
        internal TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource UploadEof { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource LastOutputOffered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource OutputExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Upload(int first = 0)
    {
        internal int Exits;
        internal async IAsyncEnumerable<DirectionalCreditValue> Items(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            try
            {
                for (var i = 0; i < UploadItems; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return new(first + i);
                }
            }
            finally { Interlocked.Increment(ref Exits); }
        }
    }

    private sealed class ProbeService(Scenario[] scenarios) : IStaticDuplexCreditProbe
    {
        public async IAsyncEnumerable<DirectionalCreditValue> ExchangeAsync(int id,
            IAsyncEnumerable<DirectionalCreditValue> input, [EnumeratorCancellation] CancellationToken ct)
        {
            var scenario = scenarios[id];
            using var stopRead = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var upload = scenario.EarlyOutput ? Task.CompletedTask : ReadAsync(scenario, input, stopRead.Token);
            try
            {
                for (var i = 0; i < (scenario.EarlyOutput ? 1 : DownloadItems); i++)
                {
                    if (i == DownloadItems - 1)
                        scenario.LastOutputOffered.TrySetResult();
                    yield return new(100 + i);
                }
                if (scenario.EarlyOutput)
                    await scenario.Proceed.Task.WaitAsync(ct);
                else
                    await upload;
            }
            finally
            {
                stopRead.Cancel();
                try { await upload; }
                catch (OperationCanceledException) when (stopRead.IsCancellationRequested) { }
                finally { scenario.OutputExit.TrySetResult(); }
            }
        }

        private static async Task ReadAsync(Scenario scenario, IAsyncEnumerable<DirectionalCreditValue> input,
            CancellationToken ct)
        {
            await scenario.Proceed.Task.WaitAsync(ct);
            var count = 0;
            await foreach (var value in input.WithCancellation(ct))
                Require(value.Number == count++ && count <= UploadItems, "Upload item order or bound failed.");
            Require(count == UploadItems, "Upload half-closed without sending all items.");
            scenario.UploadEof.TrySetResult();
        }
    }
}

[RpcContract]
public interface INamedSizedInputCreditProbe : IService
{
    ValueTask<int> UploadAsync(int index, IAsyncEnumerable<DirectionalCreditValue> left,
        IAsyncEnumerable<DirectionalCreditValue> right, CancellationToken cancellationToken);
}

[RpcContract]
public interface IStaticDuplexCreditProbe : IService
{
    IAsyncEnumerable<DirectionalCreditValue> ExchangeAsync(int id,
        IAsyncEnumerable<DirectionalCreditValue> input, CancellationToken cancellationToken);
}

[RpcContract]
public interface IStaticSizedOutputCreditProbe : IService
{
    IAsyncEnumerable<DirectionalCreditValue> ReadAsync(CancellationToken cancellationToken);
}

[RpcService]
public sealed class StaticSizedOutputCreditProbe : IStaticSizedOutputCreditProbe
{
    public async IAsyncEnumerable<DirectionalCreditValue> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        for (var item = 0; item < 8; item++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new(item);
        }
    }
}

public readonly record struct DirectionalCreditValue(int Number);

[RpcCodecSemanticIdentity(0x4449524352454449UL, 0x5457495245344231UL)]
public sealed class DirectionalCreditCodec : IRpcCodec<DirectionalCreditValue>, IRpcSizedCodec<DirectionalCreditValue>
{
    public bool CanExactSize => true;
    public bool TryGetEncodedSize(in DirectionalCreditValue value, out int size)
    {
        size = sizeof(int);
        return true;
    }

    public bool TryGetEncodedSize(in DirectionalCreditValue value, out int size, out IRpcSizedCodecSnapshot? snapshot)
    {
        snapshot = null;
        return TryGetEncodedSize(in value, out size);
    }

    public void ReleaseSnapshot(IRpcSizedCodecSnapshot? snapshot)
    {
        if (snapshot is not null)
            throw new InvalidOperationException("The fixed-size credit witness cannot allocate snapshots.");
    }

    public void Serialize(in DirectionalCreditValue value, IBufferWriter<byte> buffer)
        => throw new InvalidOperationException("The directional credit witness requires a sized send.");

    public void SerializeSized(in DirectionalCreditValue value, IBufferWriter<byte> buffer, int size,
        IRpcSizedCodecSnapshot? snapshot)
    {
        if (size != sizeof(int) || snapshot is not null)
            throw new InvalidOperationException("Expected fixed four-byte payloads.");
        BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(sizeof(int)), value.Number);
        buffer.Advance(sizeof(int));
    }

    public DirectionalCreditValue Deserialize(in ReadOnlySequence<byte> buffer)
    {
        if (buffer.Length != sizeof(int))
            throw new InvalidOperationException("Invalid credit witness payload size.");
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        buffer.CopyTo(bytes);
        return new(BinaryPrimitives.ReadInt32LittleEndian(bytes));
    }
}
