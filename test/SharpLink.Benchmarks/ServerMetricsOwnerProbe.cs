using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

// The unit/integration test host can subscribe to Activities process-wide. The
// allocation-gate executable must actually exercise a Metrics-only suspended handler.
internal static class ServerMetricsOwnerProbe
{
    internal static async Task RunAsync()
    {
        RequireNoTrace();
        var ambient = new AsyncLocal<string?>();
        var mapper = new ProbeMapper(ambient);
        var service = new ServerMetricsOwnerProbeService();
        var serverBuilder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseExceptionMapper(mapper);
        serverBuilder.ReplaceService<IServerMetricsOwnerProbe>(service);
        var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        await using var server = serverBuilder.Build();
        await using var client = SharpLinkClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .DisableRequestTimeout()
            .Build();
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await server.StartAsync(startup.Token).ConfigureAwait(false);
        await client.ConnectAsync(startup.Token).ConfigureAwait(false);
        var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IServerMetricsOwnerProbe>(client, startup.Token)
            .ConfigureAwait(false);

        var started = 0;
        var completed = 0;
        var failed = 0;
        var active = 0L;
        var duration = 0;
        var traced = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name is "sharplink.calls.started" or "sharplink.calls.completed" or
                    "sharplink.calls.failed" or "sharplink.calls.active" or "sharplink.calls.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        static bool IsServer(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (var tag in tags)
                if (tag.Key == "rpc.side" && tag.Value is "server")
                    return true;
            return false;
        }
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!IsServer(tags))
                return;
            switch (instrument.Name)
            {
                case "sharplink.calls.started":
                    if (Activity.Current?.Source.Name == "SharpLink.Server")
                        Interlocked.Increment(ref traced);
                    Interlocked.Increment(ref started);
                    break;
                case "sharplink.calls.completed":
                    Interlocked.Increment(ref completed);
                    break;
                case "sharplink.calls.failed":
                    Interlocked.Increment(ref failed);
                    ambient.Value = "meter callback";
                    throw new InvalidOperationException("injected terminal observer failure");
                case "sharplink.calls.active":
                    Interlocked.Add(ref active, value);
                    break;
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (instrument.Name == "sharplink.calls.duration" && IsServer(tags))
                Interlocked.Increment(ref duration);
        });
        listener.Start();
        RequireNoTrace();

        // Alternate successful and faulted genuinely suspended sources. A source signals
        // registration only from OnCompleted, so this cannot accidentally test the inline path.
        for (var i = 0; i < 8; i++)
        {
            var fault = (i & 1) != 0;
            var registered = service.PreparePending();
            var call = rpc.PendingAsync().AsTask();
            try
            {
                await registered.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Require(!call.IsCompleted && Volatile.Read(ref active) == 1 &&
                    Volatile.Read(ref started) == i + 1 && Volatile.Read(ref duration) == i,
                    "pending handler retains exactly one active metric");
            }
            finally
            {
                service.CompletePending(fault);
            }

            if (fault)
            {
                try
                {
                    _ = await call.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    throw new InvalidOperationException("expected mapped service failure");
                }
                catch (SharpLinkException exception)
                {
                    Require(exception.Code == SharpLinkErrorCode.FailedPrecondition, "authoritative mapped failure");
                }
            }
            else
            {
                Require(await call.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false) == 42, "original result");
            }

            Require(service.Consumed == 1, "the pending ValueTask must be consumed exactly once");
            Require(Volatile.Read(ref active) == 0 && Volatile.Read(ref duration) == i + 1 &&
                Volatile.Read(ref completed) == (i + 2) / 2 && Volatile.Read(ref failed) == (i + 1) / 2,
                $"terminal metrics precede response at iteration {i}");
        }

        Require(await rpc.InlineAsync().ConfigureAwait(false) == 7, "inline result");
        RequireNoTrace();
        var counts = $"started={started}, completed={completed}, failed={failed}, active={active}, duration={duration}, traced={traced}";
        Require(started == 9 && completed == 5 && failed == 4 && active == 0 && duration == 9 && traced == 0, counts);
        Require(mapper.Calls == 4 && !mapper.SawMeterContext, "observer AsyncLocal must not leak into exception mapping");
        Console.WriteLine($"[ServerMetricsOwner] PASS {counts}");
    }

    private static void RequireNoTrace()
        => Require(!SharpLinkTelemetry.ClientActivitySource.HasListeners() &&
            !SharpLinkTelemetry.ServerActivitySource.HasListeners(), "probe requires no Activity listeners");

    private static void Require(bool condition, string detail)
    {
        if (!condition)
            throw new InvalidOperationException($"Server metrics owner probe: {detail}");
    }

    private sealed class ProbeMapper(AsyncLocal<string?> ambient) : IRpcExceptionMapper
    {
        internal int Calls { get; private set; }
        internal bool SawMeterContext { get; private set; }

        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        {
            Calls++;
            SawMeterContext |= ambient.Value == "meter callback";
            return new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "mapped pending failure", exception);
        }
    }
}

[RpcContract]
public interface IServerMetricsOwnerProbe : IService
{
    [NonCancellable]
    ValueTask<int> PendingAsync();

    [NonCancellable]
    ValueTask<int> InlineAsync();
}

[RpcService]
public sealed class ServerMetricsOwnerProbeService : IServerMetricsOwnerProbe
{
    private readonly PendingSource _source = new();

    internal Task PreparePending() => _source.Prepare();
    internal void CompletePending(bool fault) => _source.Complete(fault);
    internal int Consumed => _source.Consumed;

    public ValueTask<int> PendingAsync() => _source.Invoke();
    public ValueTask<int> InlineAsync() => ValueTask.FromResult(7);

    private sealed class PendingSource : IValueTaskSource<int>
    {
        private readonly Lock _gate = new();
        private ManualResetValueTaskSourceCore<int> _core = new() { RunContinuationsAsynchronously = true };
        private TaskCompletionSource<bool>? _registered;
        private int _consumed;

        internal int Consumed => Volatile.Read(ref _consumed);

        internal Task Prepare()
        {
            lock (_gate)
            {
                if (_registered is not null && _consumed != 1)
                    throw new InvalidOperationException("prior pending source was not consumed");
                _core.Reset();
                _consumed = 0;
                _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _registered.Task;
            }
        }

        internal ValueTask<int> Invoke()
        {
            lock (_gate)
                return new(this, _core.Version);
        }

        internal void Complete(bool fault)
        {
            lock (_gate)
            {
                if (fault)
                    _core.SetException(new InvalidOperationException("injected pending failure"));
                else
                    _core.SetResult(42);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            lock (_gate)
                return _core.GetStatus(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            lock (_gate)
            {
                _core.OnCompleted(continuation, state, token, flags);
                _registered!.SetResult(true);
            }
        }

        public int GetResult(short token)
        {
            lock (_gate)
            {
                if (++_consumed != 1)
                    throw new InvalidOperationException("pending source was consumed more than once");
                return _core.GetResult(token);
            }
        }
    }
}
