using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace SharpLink.IntegrationTests;

public partial class TelemetryIntegrationTests
{
    private static async Task VerifyOneWayBusinessTerminalAsync()
    {
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IInterceptorTestService).Assembly, out var manifest);
        Ensure(loaded.Succeeded, "generated OneWay telemetry contract manifest");
        var contract = manifest!.Contracts.Single(item => item.ContractType == typeof(IInterceptorTestService));
        var method = contract.Methods.Single(item => item.Name == nameof(IInterceptorTestService.NotifyAsync));
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new InterceptorTestService
        {
            NotifyHandler = async value =>
            {
                entered.TrySetResult(value);
                await release.Task.ConfigureAwait(false);
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "synthetic OneWay handler failure");
            }
        };
        await using var harness = await InterceptorHarness.CreateAsync(serviceOverride: fixture);

        var observations = new ConcurrentQueue<(string Instrument, string? Side, string? Status, double Value)>();
        var clientDuration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverDuration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name is "sharplink.calls.started" or "sharplink.calls.completed" or
                    "sharplink.calls.failed" or "sharplink.calls.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        void Observe(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? side = null;
            string? status = null;
            object? contractTag = null;
            object? methodTag = null;
            foreach (var tag in tags)
            {
                switch (tag.Key)
                {
                    case "rpc.side": side = tag.Value as string; break;
                    case "rpc.sharplink.status": status = tag.Value as string; break;
                    case "rpc.sharplink.contract_id": contractTag = tag.Value; break;
                    case "rpc.sharplink.method_id": methodTag = tag.Value; break;
                }
            }

            if (contractTag is not long contractId || contractId != contract.ContractId ||
                methodTag is not long methodId || methodId != method.MethodId)
                return;

            observations.Enqueue((instrument.Name, side, status, value));
            if (instrument.Name == "sharplink.calls.duration")
            {
                if (side == "client")
                    clientDuration.TrySetResult();
                else if (side == "server")
                    serverDuration.TrySetResult();
            }
        }
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Observe(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Observe(instrument, value, tags));
        listener.Start();

        var deadline = TimeSpan.FromSeconds(5);
        var send = harness.Service.NotifyAsync(17).AsTask();
        try
        {
            Ensure(await entered.Task.WaitAsync(deadline) == 17, "server handler received the actual OneWay call");
            await send.WaitAsync(deadline);
            await clientDuration.Task.WaitAsync(deadline);
            VerifySide("client", completed: true, failed: false, durationStatus: "Ok");
            VerifySide("server", completed: false, failed: false, durationStatus: null);
        }
        finally
        {
            release.TrySetResult();
        }

        await serverDuration.Task.WaitAsync(deadline);
        VerifySide("server", completed: false, failed: true, durationStatus: "FailedPrecondition");
        VerifySide("client", completed: true, failed: false, durationStatus: "Ok");
        Ensure(observations.All(item => item.Side is "server" or "client"), "OneWay metric side must be known");

        void VerifySide(string side, bool completed, bool failed, string? durationStatus)
        {
            var events = observations.Where(item => item.Side == side).ToArray();
            var durations = events.Where(item => item.Instrument == "sharplink.calls.duration").ToArray();
            Ensure(events.Count(item => item.Instrument == "sharplink.calls.started" && item.Value == 1) == 1 &&
                   events.Count(item => item.Instrument == "sharplink.calls.completed" && item.Value == 1) == (completed ? 1 : 0) &&
                   events.Count(item => item.Instrument == "sharplink.calls.failed" && item.Value == 1 &&
                       item.Status == durationStatus) == (failed ? 1 : 0) &&
                   events.Length == 1 + (completed ? 1 : 0) + (failed ? 1 : 0) + (durationStatus is null ? 0 : 1),
                $"OneWay {side}: exactly one start and only the expected success/failure terminal");
            Ensure(durations.Length == (durationStatus is null ? 0 : 1) &&
                   durations.All(item => item.Status == durationStatus && double.IsFinite(item.Value) && item.Value >= 0),
                $"OneWay {side}: actual terminal duration must be {durationStatus ?? "absent"}");
        }
    }
}
