using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharpLink.Hosting;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedHostStartupKeepsEveryCleanupFailureAndReleasesBothServicesOnce(bool failCleanup)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        var startup = new InvalidOperationException("Third node failed to start.");
        var firstError = new IOException("First transport failed to close.");
        var secondError = new IOException("Second transport failed to close.");
        var released = new ConcurrentQueue<string>();
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        AddNode("first", firstError);
        AddNode("second", secondError);
        services.AddSharpLinkNode("third", builder => builder.UseRuntimeContext(runtime).AllowAnonymous("in")
            .Listen("in", async token =>
            {
                starting.SetResult();
                await finish.Task.WaitAsync(token);
                throw startup;
            }));

        var a = new Counter(1);
        var b = new Counter(2);
        var provider = services.BuildServiceProvider();
        try
        {
            // Reverse construction order so DI ownership cannot stand in for startup order.
            var third = provider.GetRequiredKeyedService<SharpLinkNode>("third");
            var second = provider.GetRequiredKeyedService<SharpLinkNode>("second");
            var first = provider.GetRequiredKeyedService<SharpLinkNode>("first");
            var accessor = provider.GetRequiredService<ISharpLinkNodeAccessor>();
            var host = (IHostedService)accessor;
            runtime.Dispose();
            var start = host.StartAsync(ct);
            try
            {
                if (await Task.WhenAny(starting.Task, start).WaitAsync(ct) == start) await start;
                await ActivateAsync(accessor.GetNode("first"), a, 41);
                await ActivateAsync(accessor.GetNode("second"), b, 40);
                Check(EndpointLeases(runtime) == 3 && released.IsEmpty && a.Released == 0 && b.Released == 0,
                    "A service or endpoint was released before startup failed.");
            }
            finally { finish.TrySetResult(); }

            await CheckStartupAsync(start);
            Check(first.State == NodeState.Stopped && second.State == NodeState.Stopped &&
                third.State == NodeState.Faulted && ReferenceEquals(third.Fault, startup) &&
                !accessor.TryGetNode("first", out _) && !accessor.TryGetNode("second", out _) &&
                !accessor.TryGetNode("third", out _), "Rollback left a node published or changed the startup fault.");
            CheckReleased();
            await ExpectAsync<ObjectDisposedException>(() => Task.FromResult(runtime.Codecs.GetCodec<int>()), _ => true);

            // A later startup observer sees the original attempt. Stop only reports cleanup.
            await CheckStartupAsync(host.StartAsync(ct));
            if (failCleanup)
                await ExpectAsync<AggregateException>(() => host.StopAsync(ct), error => HasFailures(error, false));
            else await host.StopAsync(ct);
        }
        finally
        {
            // DI may re-observe an already failed node disposal. Only the injected errors are expected.
            try { await provider.DisposeAsync().AsTask().WaitAsync(ct); }
            catch (AggregateException error) when (failCleanup && error.Flatten().InnerExceptions is { Count: > 0 } failures &&
                failures.All(e => e == firstError || e == secondError))
            { }
        }
        CheckReleased();

        void AddNode(string name, IOException error)
            => services.AddSharpLinkNode(name, builder => builder.UseRuntimeContext(runtime).Gateway("api")
                .AllowAnonymous("api", "out").Dial("out", () => new RollbackDialer(() =>
                {
                    released.Enqueue(name);
                    return failCleanup ? ValueTask.FromException(error) : default;
                })));

        async Task ActivateAsync(SharpLinkNode node, Counter counter, int value)
        {
            var service = await node.CreateServiceAsync<INodeV5Counter>(_ => counter, RpcLifetime.Singleton, Expose.On("api"), ct);
            var method = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods.Single(m => m.Name == "Add");
            await using var call = await service.AcquireGatewayAsync("api", method.MethodId, new("active", null), ct);
            Check(await call.Instance.Add(value, ct) == 42, "The hosted service did not execute before rollback.");
        }

        Task CheckStartupAsync(Task start) => failCleanup
            ? ExpectAsync<AggregateException>(() => start.WaitAsync(ct), error => HasFailures(error, true))
            : ExpectAsync<InvalidOperationException>(() => start.WaitAsync(ct), error => ReferenceEquals(error, startup));

        bool HasFailures(AggregateException error, bool includeStartup)
        {
            // Rollback order is observable in the callbacks. The aggregate can contain nested transport failures.
            var failures = error.Flatten().InnerExceptions;
            return failures.Count == (includeStartup ? 3 : 2) && (!includeStartup || failures.Contains(startup)) &&
                failures.Contains(firstError) && failures.Contains(secondError);
        }

        void CheckReleased() => Check(released.SequenceEqual(["second", "first"]) &&
            a.Released == 1 && b.Released == 1 && EndpointLeases(runtime) == 0,
            "Rollback skipped, reordered or repeated transport, singleton or runtime cleanup.");
    }
}
