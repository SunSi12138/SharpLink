using System.Reflection;

namespace SharpLink.IntegrationTests;

public class PlainOneWayPermitIntegrationTests
{
    private const int Slots = 16;

    [Test]
    [NotInParallel]
    public async Task PendingOneWayCallsShouldShareUnarySlotsAndDrainOnEveryOutcome()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var service = new Gate();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 32;
                options.FlowControl.MaxConcurrentCallsPerServer = 32;
            });
        builder.ReplaceService<IPlainOneWayPermitProbe>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync(timeout.Token);
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTcp(IPAddress.Loopback.ToString(), port).Build();
        await client.ConnectAsync(timeout.Token);
        var rpc = await client.PrepareTestServiceAsync<IPlainOneWayPermitProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var admission = (ServerCallAdmission)typeof(SharpLinkServer)
            .GetField("_callAdmission", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!;

        try
        {
            for (var i = 0; i < Slots; i++)
                await rpc.HoldAsync(i).AsTask().WaitAsync(timeout.Token);
            await service.Entered.Task.WaitAsync(timeout.Token);

            // Do not mistake local send completion for the lifetime of a server permit.
            Ensure(connection.ActiveCalls == Slots && server.ActiveCallCountForDiagnostics == Slots,
                "all OneWay handlers must still own capacity");
            var overflow = Reserve(admission, connection);
            try
            {
                Ensure(overflow.HeapOwner is not null, "no plain slot may be reused while the handlers are pending");
            }
            finally
            {
                overflow.Dispose();
            }

            Ensure(await rpc.PingAsync(41).AsTask().WaitAsync(timeout.Token) == 42,
                "the same connection must accept Unary beyond the slot count");
        }
        finally
        {
            service.Release.TrySetResult();
        }

        while (connection.ActiveCalls != 0 || server.ActiveCallCountForDiagnostics != 0 ||
               connection.CallCancellations.Count != 0 || connection.PreparedBindings.Snapshot().Users != 0)
            await Task.Delay(1, timeout.Token);

        // The active counter drops just before a slot publishes its free generation.
        // Observe a complete simultaneous rental rather than assuming those writes are atomic.
        var rentals = new ServerDispatchPermit[Slots];
        while (true)
        {
            var acquired = 0;
            try
            {
                while (acquired < Slots)
                {
                    var permit = Reserve(admission, connection);
                    rentals[acquired++] = permit;
                    if (permit.HeapOwner is not null)
                        break;
                }
                if (acquired == Slots && rentals[^1].HeapOwner is null)
                    break;
            }
            finally
            {
                while (acquired > 0)
                    rentals[--acquired].Dispose();
            }
            await Task.Delay(1, timeout.Token);
        }
        Ensure(connection.ActiveCalls == 0 && server.ActiveCallCountForDiagnostics == 0,
            "both capacity counters must drain after reuse");
        Ensure(await rpc.PingAsync(99).AsTask().WaitAsync(timeout.Token) == 100 &&
               ReferenceEquals(ServerRegistryTestAccessor.ActiveConnections(server).Values.Single(), connection),
            "the original physical connection must survive handler failure and cancellation");
    }

    private static ServerDispatchPermit Reserve(ServerCallAdmission admission, ServerConnectionState connection)
    {
        var result = admission.TryReserveDispatchCall(connection, false, true, out var permit);
        Ensure(result == ServerCallAdmissionResult.Acquired, "the slot cache must not act as an admission limit");
        return permit;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class Gate : IPlainOneWayPermitProbe
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;

        public async ValueTask HoldAsync(int index)
        {
            if (Interlocked.Increment(ref _entered) == Slots)
                Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            if (index == 0)
                throw new InvalidOperationException("OneWay handler failed");
            if (index == 1)
                throw new OperationCanceledException();
        }

        public ValueTask<int> PingAsync(int value) => new(value + 1);
    }
}

[RpcContract]
public interface IPlainOneWayPermitProbe : IService
{
    [Oneway]
    [NonCancellable]
    ValueTask HoldAsync(int index);

    [NonCancellable]
    ValueTask<int> PingAsync(int value);
}
