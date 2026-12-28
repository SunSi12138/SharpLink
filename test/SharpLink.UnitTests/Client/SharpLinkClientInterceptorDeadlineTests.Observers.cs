using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public partial class SharpLinkClientInterceptorDeadlineTests
{
    private static async Task VerifyPooledDeadlineObserverAsync()
    {
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var interceptor = new ObserverSequenceInterceptor(ambient);
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(TimeProvider.System);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        var inspector = (ISharpLinkClientDrainInspector)client;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var fault = new InvalidOperationException("pooled observer failure");
        var invocations = new ValueTask<int>[4];

        // Complete multiple logical operations without consuming their public
        // results. The private deadline observer must still be consumed by
        // the chain exactly once; a later call cannot overwrite an old result.
        for (var i = 0; i < invocations.Length; i++)
        {
            var source = new PendingShortCircuitInterceptor(sourceBacked: true);
            interceptor.NextSource = source;
            ambient.Value = "caller-" + i;
            var expectedAmbient = ambient.Value;
            var invocation = invocations[i] = InvokeUnary(client, SharpLinkClient.PreparedBindingSite.Unprepared);
            Ensure(!invocation.IsCompleted && source.Calls == 1 &&
                ReferenceEquals(interceptor.ObservedAmbient, expectedAmbient) && ambient.Value == expectedAmbient,
                "async launch must restore caller context and suspend on the real interceptor source");

            var outcome = i == 1 ? 1 : i == 2 ? 2 : 0;
            source.Publish(outcome, fault, cancellation.Token, value: 101 + i);
            var started = Stopwatch.GetTimestamp();
            while (!invocation.IsCompleted || inspector.ActiveCallCount != 0)
            {
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(5))
                    throw new TimeoutException("private observer did not complete before public consumption");
                await Task.Delay(1);
            }

            Ensure(source.Consumptions == 1 && ambient.Value == expectedAmbient,
                "logical completion consumes the physical source once without changing caller context");
            var context = interceptor.LastContext ?? throw new InvalidOperationException("missing context");
            Ensure(context.Status == (outcome == 0 ? SharpLinkInvocationStatus.Succeeded :
                outcome == 1 ? SharpLinkInvocationStatus.Failed : SharpLinkInvocationStatus.Cancelled),
                "the outer chain records the original terminal status before public consumption");
        }

        // Consume in reverse order, after the private observer has been able
        // to reuse its state on intervening calls.
        for (var i = invocations.Length - 1; i >= 0; i--)
        {
            int? result = null;
            Exception? error = null;
            try { result = await invocations[i].ConfigureAwait(false); }
            catch (Exception exception) { error = exception; }

            Ensure(i switch
            {
                1 => ReferenceEquals(error, fault),
                2 => error is OperationCanceledException canceled &&
                    canceled.CancellationToken == cancellation.Token,
                _ => error is null && result == 101 + i,
            }, "delayed public consumption preserves each original outcome");
        }
        Ensure(inspector.ActiveCallCount == 0 && client.ClusterState == SharpLinkClusterState.Inactive,
            "all logical calls drain without a physical connection");
    }

    private static async Task VerifyTypedChainPoolingBoundariesAsync()
    {
        var clock = TimeProvider.System;
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), clock);
        Ensure(SharpLinkClient.CanUseTypedOwner<RpcEmptyRequest, int>(deadline, clock),
            "noncollectible timed System Unary is eligible for the pooled typed chain");
        var customClock = new ManualTimeProvider();
        Ensure(!SharpLinkClient.CanUseTypedOwner<RpcEmptyRequest, int>(default, clock) &&
            !SharpLinkClient.CanUseTypedOwner<RpcEmptyRequest, int>(
                RpcDeadline.Create(TimeSpan.FromSeconds(30), customClock), customClock),
            "untimed and custom-clock paths stay on the ordinary builder");

        // An actual collectible response and request type must select the
        // fallback; a suspended local RPC verifies the response path without
        // creating a transport or registering a codec in a global cache.
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("SharpLink.TypedChain.CollectibleProbe"), AssemblyBuilderAccess.RunAndCollect);
        var type = assembly.DefineDynamicModule("Probe")
            .DefineType("CollectibleResponse", TypeAttributes.Public | TypeAttributes.Class)
            .CreateType()!;
        Ensure(type.IsCollectible, "the probe must use an actual collectible type");
        var probe = typeof(SharpLinkClientInterceptorDeadlineTests).GetMethod(
            nameof(VerifyCollectibleTypedChainAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        await (Task)probe.MakeGenericMethod(type).Invoke(null, null)!;

        var interceptor = new CompletedTypedChainInterceptor<int>();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(TimeProvider.System);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        var inspector = (ISharpLinkClientDrainInspector)client;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var fault = new InvalidOperationException("completed typed chain fault");
        // Exercise success, completed failure and completed cancellation before
        // the internal consumer is selected. Every logical count must drain
        // even while the public ValueTask is deliberately left unconsumed.
        var results = new ValueTask<int>[6];
        for (var i = 0; i < results.Length; i++)
        {
            interceptor.Outcome = i % 3 == 0
                ? ValueTask.FromResult(201 + i)
                : i % 3 == 1
                    ? ValueTask.FromException<int>(fault)
                    : ValueTask.FromCanceled<int>(cancellation.Token);
            results[i] = InvokeUnary(client, SharpLinkClient.PreparedBindingSite.Unprepared);
            Ensure(results[i].IsCompleted && inspector.ActiveCallCount == 0,
                "an already terminal chain must complete logical ownership before public consumption");
        }

        for (var i = results.Length - 1; i >= 0; i--)
        {
            Exception? error = null;
            int? value = null;
            try { value = await results[i].ConfigureAwait(false); }
            catch (Exception exception) { error = exception; }
            Ensure((i % 3) switch
            {
                0 => error is null && value == 201 + i,
                1 => ReferenceEquals(error, fault),
                _ => error is OperationCanceledException canceled &&
                    canceled.CancellationToken == cancellation.Token,
            }, "the completed chain preserves its exact outcome after other calls");
        }
        Ensure(interceptor.Calls == results.Length && inspector.ActiveCallCount == 0 &&
            client.ClusterState == SharpLinkClusterState.Inactive, "completed short circuits drain once");
    }

    private static async Task VerifyCollectibleTypedChainAsync<T>()
    {
        var clock = TimeProvider.System;
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), clock);
        Ensure(typeof(T).IsCollectible &&
            !SharpLinkClient.CanUseTypedOwner<RpcEmptyRequest, T>(deadline, clock) &&
            !SharpLinkClient.CanUseTypedOwner<T, int>(deadline, clock),
            "collectible request and response types must both select the ordinary builder");
        var source = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptor = new CompletedTypedChainInterceptor<T>
        {
            Outcome = new ValueTask<T>(source.Task),
        };
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(clock);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        var request = default(RpcEmptyRequest);
        var expected = Activator.CreateInstance<T>();
        var invocation = client.InvokeUnary(SMethod, in request, RpcEmptyRequestCodec.Instance,
            new ShortCircuitCodec<T>(), metadata: null, cancellationToken: default,
            SharpLinkClient.PreparedBindingSite.Unprepared);
        try
        {
            Ensure(!invocation.IsCompleted && interceptor.Calls == 1,
                "the collectible typed chain must actually suspend");
        }
        finally
        {
            source.TrySetResult(expected);
        }
        var value = await invocation.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(ReferenceEquals(value, expected) && ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
            client.ClusterState == SharpLinkClusterState.Inactive,
            "the collectible fallback returns its original response and drains without transport");
    }

    private sealed class ShortCircuitCodec<T> : IRpcCodec<T>
    {
        public void Serialize(in T value, IBufferWriter<byte> buffer)
            => throw new InvalidOperationException("short circuit must not serialize");

        public T? Deserialize(in ReadOnlySequence<byte> buffer)
            => throw new InvalidOperationException("short circuit must not deserialize");
    }

    private sealed class CompletedTypedChainInterceptor<T> : ISharpLinkInterceptor
    {
        internal ValueTask<T> Outcome;
        internal int Calls;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Calls++;
            return ExactResult<T, TResponse>(Outcome);
        }
    }

    private sealed class ObserverSequenceInterceptor(AsyncLocal<string?> ambient) : ISharpLinkInterceptor
    {
        internal PendingShortCircuitInterceptor? NextSource;
        internal SharpLinkInvocationObservation? LastContext;
        internal string? ObservedAmbient;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            ObservedAmbient = ambient.Value;
            ambient.Value = "interceptor";
            LastContext = next.Observe();
            var source = NextSource ?? throw new InvalidOperationException("missing source");
            NextSource = null;
            return source.InvokeAsync(request, context, next);
        }
    }
}
