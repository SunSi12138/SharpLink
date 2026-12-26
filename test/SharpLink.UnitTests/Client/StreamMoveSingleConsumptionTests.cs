using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public sealed class StreamMoveSingleConsumptionTests
{
    [Test]
    public async Task LogicalStreamConsumesEachCompletedSourceOnce()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        foreach (var suspend in new[] { false, true })
        {
            var source = new CompletedMoves(suspend);
            // Supply the same one logical reservation the invoker owns before wrapping its backend.
            Interlocked.Increment(ref ActiveLogicalInvocations(client));
            var stream = CompleteLogicalInvocation(client, source);
            await VerifyMoves(stream, source);
            await Assert.That(((ISharpLinkClientDrainInspector)client).ActiveCallCount).IsEqualTo(0);
        }
    }

    [Test]
    public async Task TelemetryStreamConsumesEachCompletedSourceOnce()
    {
        var method = new RpcMethodDescriptor(1, 3, RpcMethodKind.ServerStreaming,
            HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        foreach (var suspend in new[] { false, true })
        {
            var source = new CompletedMoves(suspend);
            var stream = ObserveStream<int>(null, method, source, ClientCallLifetimeSource.None,
                SharpLinkTelemetryDetailMode.Detailed, new RpcMetricIdentity(method));
            await VerifyMoves(stream, source);

            var logicalSource = new CompletedMoves(suspend);
            Interlocked.Increment(ref ActiveLogicalInvocations(client));
            var logical = ObserveLogicalStream(client, method, logicalSource, ClientCallLifetimeSource.None,
                SharpLinkTelemetryDetailMode.Detailed, new RpcMetricIdentity(method));
            await VerifyMoves(logical, logicalSource);
            await Assert.That(((ISharpLinkClientDrainInspector)client).ActiveCallCount).IsEqualTo(0);
        }
    }

    [Test]
    public async Task TelemetryStreamReleasesLogicalCallOnceOnPendingCancellation()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var method = new RpcMethodDescriptor(1, 3, RpcMethodKind.ServerStreaming,
            HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
        var source = new CompletedMoves(suspend: true);
        Interlocked.Increment(ref ActiveLogicalInvocations(client));
        var stream = ObserveLogicalStream(client, method, source, ClientCallLifetimeSource.None,
            SharpLinkTelemetryDetailMode.Detailed, new RpcMetricIdentity(method));
        var cancellation = new OperationCanceledException();
        await using (var enumerator = stream.GetAsyncEnumerator())
        {
            var move = enumerator.MoveNextAsync();
            source.FailMove(cancellation);
            try
            {
                await move;
                throw new InvalidOperationException("The pending stream move lost cancellation.");
            }
            catch (OperationCanceledException exception) when (ReferenceEquals(exception, cancellation)) { }
            await Assert.That(source.Gets).IsEqualTo(1);
            await Assert.That(((ISharpLinkClientDrainInspector)client).ActiveCallCount).IsEqualTo(0);
        }
        await Assert.That(((ISharpLinkClientDrainInspector)client).ActiveCallCount).IsEqualTo(0);
    }

    private static async Task VerifyMoves(IAsyncEnumerable<int> stream, CompletedMoves source)
    {
        await using var enumerator = stream.GetAsyncEnumerator();
        bool first = await StartMove(enumerator, source);
        int firstGets = source.Gets;
        int value = enumerator.Current;
        bool second = await StartMove(enumerator, source);
        int secondGets = source.Gets - firstGets;

        await Assert.That(first).IsTrue();
        await Assert.That(value).IsEqualTo(42);
        await Assert.That(second).IsFalse();
        await Assert.That((firstGets, secondGets)).IsEqualTo((1, 1));
    }

    private static ValueTask<bool> StartMove(IAsyncEnumerator<int> enumerator, CompletedMoves source)
    {
        var result = enumerator.MoveNextAsync();
        if (source.Suspends)
        {
            if (result.IsCompleted || source.Registrations != source.Gets + 1)
                throw new InvalidOperationException("The logical move must have registered on a pending source.");
            source.ReleaseMove();
        }
        return result;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLogicalInvocations")]
    private static extern ref int ActiveLogicalInvocations(SharpLinkClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CompleteLogicalInvocation")]
    private static extern IAsyncEnumerable<T> CompleteLogicalInvocation<T>(SharpLinkClient client, IAsyncEnumerable<T> invocation);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ObserveStream")]
    private static extern IAsyncEnumerable<T> ObserveStream<T>(SharpLinkClient? declaringType, RpcMethodDescriptor method,
        IAsyncEnumerable<T> stream, ClientCallLifetimeSource lifetimeSource, SharpLinkTelemetryDetailMode detailMode,
        RpcMetricIdentity? metricIdentity);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ObserveLogicalStream")]
    private static extern IAsyncEnumerable<T> ObserveLogicalStream<T>(SharpLinkClient client, RpcMethodDescriptor method,
        IAsyncEnumerable<T> stream, ClientCallLifetimeSource lifetimeSource, SharpLinkTelemetryDetailMode detailMode,
        RpcMetricIdentity? metricIdentity);

    private sealed class CompletedMoves(bool suspend = false) : IAsyncEnumerable<int>, IAsyncEnumerator<int>, IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _move;
        private bool _hasItem = true;
        internal bool Suspends => suspend;
        internal int Gets { get; private set; }
        internal int Registrations { get; private set; }
        public int Current => 42;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            _move.Reset();
            if (!suspend)
                ReleaseMove();
            return new(this, _move.Version);
        }

        internal void FailMove(Exception exception) => _move.SetException(exception);

        internal void ReleaseMove()
        {
            var hasItem = _hasItem;
            _hasItem = false;
            _move.SetResult(hasItem);
        }

        public bool GetResult(short token)
        {
            Gets++;
            return _move.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _move.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Registrations++;
            _move.OnCompleted(continuation, state, token, flags);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
