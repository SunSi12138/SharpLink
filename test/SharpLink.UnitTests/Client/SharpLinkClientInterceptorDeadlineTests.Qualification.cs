using System.Linq;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public partial class SharpLinkClientInterceptorDeadlineTests
{
    private static async Task VerifySystemPoolQualificationAsync()
    {
        const int count = 128;
        var clock = TimeProvider.System;
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var itemsField = typeof(UnaryInterceptorDeadlineRace.RetainedPool)
            .GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var timerField = typeof(UnaryInterceptorDeadlineRace)
            .GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var shardsField = typeof(UnaryInterceptorDeadlineScheduler)
            .GetField("_shards", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var occupiedField = typeof(UnaryInterceptorDeadlineScheduler.Shard)
            .GetField("_occupied", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var prior = new HashSet<UnaryInterceptorDeadlineRace>(ReferenceEqualityComparer.Instance);

        for (var wave = 0; wave < 4; wave++)
        {
            var expires = wave == 3;
            var sources = new PendingShortCircuitInterceptor[count];
            var races = new UnaryInterceptorDeadlineRace.Receipt<SharpLinkClientInvocationResult>[count];
            var waits = new Task[count];
            var budget = TimeSpan.FromSeconds(expires ? 2 : 30);
            var deadline = RpcDeadline.Create(budget, clock);
            var overflow = 0;
            var hits = 0;
            try
            {
                // All entries coexist before any success is published. Force
                // the one-shard overflow boundary rather than infer saturation
                // from worker count alone.
                for (var i = 0; i < count; i++)
                {
                    sources[i] = new PendingShortCircuitInterceptor(sourceBacked: true);
                    races[i] = pool.Rent(sources[i].CreateInvocation(), deadline);
                    if (prior.Contains(races[i])) hits++;
                    waits[i] = races[i].WaitForReadyAsync().AsTask();
                    Ensure(!waits[i].IsCompleted, "every source must actually be pending");
                    if (timerField.GetValue(races[i]) is not null) overflow++;
                }
                Ensure(overflow == count - UnaryInterceptorDeadlineScheduler.ShardCapacity,
                    "the full shard must use exactly one private fallback timer per overflow registration");
                Ensure(wave == 0 ? hits == 0 : hits == prior.Count,
                    "the next burst rents the entire retained stock before allocating misses");

                if (!expires)
                {
                    // Distinct publisher workers, out-of-order completions.
                    await Task.WhenAll(Enumerable.Range(0, count).Select(i =>
                        Task.Run(() => sources[count - 1 - i].Publish(0,
                            new InvalidOperationException("unused"), default, value: count - 1 - i))))
                        .WaitAsync(TimeSpan.FromSeconds(10));
                }

                await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(10));
                var observed = clock.GetTimestamp();
                if (expires)
                    Ensure(deadline.IsExpired(observed), "real timers must not win before the absolute deadline");

                // Concurrent logical consumers contend on the owner pool.
                await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
                {
                    try
                    {
                        var claimed = races[i].TryClaim(out var result);
                        Ensure(expires ? !claimed : claimed && result.GetValue<int>() == i,
                            "each ready lease retains its own outcome");
                    }
                    finally { races[i].Dispose(); }
                }))).WaitAsync(TimeSpan.FromSeconds(10));

                if (expires)
                {
                    for (var i = 0; i < count; i++)
                        sources[i].Publish(i % 3, new InvalidOperationException("late fault"), new CancellationToken(true), i);
                }
                await Task.WhenAll(sources.Select(source => source.Consumed)).WaitAsync(TimeSpan.FromSeconds(10));
                Ensure(sources.All(source => source.Consumptions == 1),
                    "all original physical sources are consumed exactly once");

                var shard = ((Array)shardsField.GetValue(scheduler)!).GetValue(0)!;
                Ensure((ulong)occupiedField.GetValue(shard)! == 0, "no drained registration may retain an owner");
                var retained = ((UnaryInterceptorDeadlineRace?[])itemsField.GetValue(pool)!)
                    .OfType<UnaryInterceptorDeadlineRace>().ToArray();
                Ensure(retained.Length <= UnaryInterceptorDeadlineRace.RetainedPool.Capacity &&
                    retained.Distinct(ReferenceEqualityComparer.Instance).Count() == retained.Length,
                    "retained owner stock is bounded and unique");
                if (expires)
                    Ensure(retained.Length == 0, "expired leases must never be retained");
                else
                    Ensure(retained.Length == UnaryInterceptorDeadlineRace.RetainedPool.Capacity,
                        "a successful burst fills exactly the bounded owner stock");
                Console.WriteLine($"R7_POOL_WAVE wave={wave} operations={count} hits={hits} misses={count - hits} " +
                    $"overflow={overflow} retained={retained.Length} expiry={expires} " +
                    $"expiryOvershootMs={(expires ? clock.GetElapsedTime(deadline.Timestamp, observed).TotalMilliseconds : 0):F3}");
                prior = new HashSet<UnaryInterceptorDeadlineRace>(retained, ReferenceEqualityComparer.Instance);
            }
            finally
            {
                for (var i = 0; i < count; i++)
                {
                    if (sources[i] is { IsPublished: false } source)
                        source.Publish(0, new InvalidOperationException("cleanup"), default, i);
                    races[i]?.Dispose();
                }
            }
        }
    }
}
