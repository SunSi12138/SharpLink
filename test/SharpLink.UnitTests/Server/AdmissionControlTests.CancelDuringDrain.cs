using System.Diagnostics.Metrics;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed partial class AdmissionControlTests
{
    [Test]
    [NotInParallel]
    public async Task NativeCallerCancellationWinsDrainAfterQueueReservation()
    {
        foreach (var deferred in new[] { false, true })
        {
            var options = new SharpLinkAdmissionControlOptions
            {
                MaxQueuedCalls = 1,
                MaxQueuedBytes = 64,
                MaxQueueDelay = TimeSpan.FromSeconds(30)
            };
            options.Global.UseConcurrency(1);
            await using var controller = SharpLinkAdmissionController.Create(options, []);
            var context = new AdmissionRequestContext(1, 2, RpcMethodKind.Unary, "conn-1", null, null, null);
            using var holder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
            using var call = RentPlainAdmissionCall(61);
            using var caller = new CancellationTokenSource();

            // The queue counter runs synchronously after reservation and before FIFO registration.
            using var listener = new MeterListener();
            listener.InstrumentPublished = static (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name == "sharplink.admission.calls.queued")
                    meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, delta, _, _) =>
            {
                if (delta != 1 || controller.QueuedCalls != 1)
                    return;
                if (deferred)
                    call.TryCancel(ServerCallCancellationReason.RemoteCancel);
                else
                    caller.Cancel();
                controller.StopAccepting();
            });
            listener.Start();

            var pending = controller.AcquireAsync(context, 16, true, default,
                deferred ? default : caller.Token, queuedPlainCall: call);
            try
            {
                _ = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                throw new Exception("draining during queue registration must preserve caller cancellation");
            }
            catch (TaskCanceledException exception)
            {
                var limiter = controller.GlobalConcurrencyStateForTests!;
                Ensure(controller.Kernel.IsDraining && exception.CancellationToken.IsCancellationRequested &&
                       exception.CancellationToken != caller.Token && controller.QueuedCalls == 0 &&
                       controller.QueuedBytes == 0 && limiter.WaitingCount == 0 &&
                       controller.ActivePermits == 1 && limiter.ActiveCount == 1,
                    "caller cancellation must escape with a private token and leave only the holder active");
            }
        }
    }
}
