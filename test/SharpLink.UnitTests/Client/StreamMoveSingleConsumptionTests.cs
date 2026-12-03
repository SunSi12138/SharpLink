using System.Reflection;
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
        var source = new CompletedMoves();
        // Supply the same one logical reservation the invoker owns before wrapping its backend.
        Interlocked.Increment(ref ActiveLogicalInvocations(client));
        var stream = CompleteLogicalInvocation(client, source);
        await VerifyMoves(stream, source);
        await Assert.That(((ISharpLinkClientDrainInspector)client).ActiveCallCount).IsEqualTo(0);
    }

    [Test]
    public async Task TelemetryStreamConsumesEachCompletedSourceOnce()
    {
        var source = new CompletedMoves();
        var method = new RpcMethodDescriptor(1, 3, RpcMethodKind.ServerStreaming,
            HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
        var registeredMethod = new SharpLinkClient.RegisteredClientMethod(method);
        var stream = ObserveStream<int>(null, registeredMethod, source, ClientCallLifetimeSource.None,
            SharpLinkTelemetryDetailMode.Detailed);
        var fields = stream.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        // The observation wrapper must not duplicate the method descriptor or its identity.
        if (Array.Exists(fields, field => field.FieldType == typeof(RpcMethodDescriptor) || field.FieldType == typeof(RpcMetricIdentity)) ||
            Array.FindAll(fields, field => field.FieldType == typeof(SharpLinkClient.RegisteredClientMethod)).Length != 1)
            throw new InvalidOperationException("Telemetry stream must capture only one registered method reference.");
        if (!ReferenceEquals(Array.Find(fields, field => field.FieldType == typeof(SharpLinkClient.RegisteredClientMethod))!.GetValue(stream), registeredMethod))
            throw new InvalidOperationException("Telemetry stream must reuse the exact registered method.");
        await VerifyMoves(stream, source);
    }

    private static async Task VerifyMoves(IAsyncEnumerable<int> stream, CompletedMoves source)
    {
        await using var enumerator = stream.GetAsyncEnumerator();
        bool first = await enumerator.MoveNextAsync();
        int firstGets = source.Gets;
        int value = enumerator.Current;
        bool second = await enumerator.MoveNextAsync();
        int secondGets = source.Gets - firstGets;

        await Assert.That(first).IsTrue();
        await Assert.That(value).IsEqualTo(42);
        await Assert.That(second).IsFalse();
        await Assert.That((firstGets, secondGets)).IsEqualTo((1, 1));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeLogicalInvocations")]
    private static extern ref int ActiveLogicalInvocations(SharpLinkClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CompleteLogicalInvocation")]
    private static extern IAsyncEnumerable<T> CompleteLogicalInvocation<T>(SharpLinkClient client, IAsyncEnumerable<T> invocation);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ObserveStream")]
    private static extern IAsyncEnumerable<T> ObserveStream<T>(SharpLinkClient? declaringType,
        SharpLinkClient.RegisteredClientMethod method, IAsyncEnumerable<T> stream,
        ClientCallLifetimeSource lifetimeSource, SharpLinkTelemetryDetailMode detailMode);

    private sealed class CompletedMoves : IAsyncEnumerable<int>, IAsyncEnumerator<int>, IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _move;
        private bool _hasItem = true;
        internal int Gets { get; private set; }
        public int Current => 42;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            _move.Reset();
            _move.SetResult(_hasItem);
            _hasItem = false;
            return new(this, _move.Version);
        }

        public bool GetResult(short token)
        {
            Gets++;
            return _move.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _move.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _move.OnCompleted(continuation, state, token, flags);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
