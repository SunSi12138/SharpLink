using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static partial class Program
{
    private const int Concurrency = 8;
    private const int WarmPerWorker = 128;
    private const int MeasuredPerWorker = 1024;
    private const ushort Detail = SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency;
    private const string Message = "Server admission rejected the call (admission_concurrency; global/concurrency).";

    private static async Task Main(string[] args)
    {
        if (args is not [("denied" or "admitted" or "partitioned" or "lifecycle")])
            throw new ArgumentException("Expected denied, admitted, partitioned or lifecycle.");
        bool denied = args[0] == "denied", partitioned = args[0] == "partitioned", lifecycle = args[0] == "lifecycle";
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = limit.Token;
        var service = new CapacityProofService();
        var selector = new SelectorWitness();
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 32;
                options.FlowControl.MaxConcurrentCallsPerServer = 32;
            })
            .UseAdmissionControl(options =>
            {
                options.Global.UseConcurrency(denied ? 1 : 16);
                if (partitioned)
                {
                    options.UsePartition(selector.Observe, rule =>
                    {
                        rule.MaxPartitions = 4;
                        rule.UseConcurrency(16);
                    });
                }
            })
            .ReplaceService<ICapacityProof>(service);
        int port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        var server = (SharpLinkServer)builder.Build();
        await using var serverLifetime = server;
        await server.StartAsync();
        var outcomes = new Admission(Concurrency * (WarmPerWorker + MeasuredPerWorker) + 2);
        await using var caller = CreateClient("inline-admission-cts", port, outcomes);
        await using var holder = CreateClient("inline-admission-control", port, null);
        await caller.ConnectAsync(token);
        await holder.ConnectAsync(token);
        var proxy = caller.CreateProxy<ICapacityProof>();
        var holderProxy = holder.CreateProxy<ICapacityProof>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(10), token);
        await holderProxy.PrepareAsync(TimeSpan.FromSeconds(10), token);
        var first = Session(caller);
        var second = Session(holder);
        Check(first != second, "two different prepared sessions");

        if (lifecycle)
        {
            bool? plainToken = null, cancelledToken = null;
            try
            {
                ServerCallCancellationState.BeforeRequestActivationForTests = state => plainToken = state.InvocationToken.CanBeCanceled;
                Check(await holderProxy.Service.TryAsync(42) == 42 && plainToken.HasValue, "no activation of admitted plain unary");
                ServerCallCancellationState.BeforeRequestActivationForTests = state => cancelledToken = state.InvocationToken.CanBeCanceled;
                using var cancellation = new CancellationTokenSource();
                var pending = holderProxy.Service.CancellableHoldAsync(cancellation.Token).AsTask();
                await service.CancelEntered.Task.WaitAsync(token);
                Check(cancelledToken == true, "cancellable call lost its private invocation token");
                cancellation.Cancel();
                try
                {
                    _ = await pending.WaitAsync(token);
                    throw new InvalidOperationException("Expected caller cancellation.");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                await service.CancelObserved.Task.WaitAsync(token);
            }
            finally { ServerCallCancellationState.BeforeRequestActivationForTests = null; }
            while (server.ActiveCallCountForDiagnostics != 0)
                await Task.Delay(1, token);
            Check(await proxy.Service.TryAsync(42) == 42 && outcomes.Complete &&
                outcomes.Succeeded == 1 && Session(caller) == first && Session(holder) == second,
                "same session must recover after live cancellation");
            Console.WriteLine(JsonSerializer.Serialize(new { Mode = args[0], PlainActivationToken = plainToken,
                CancellableActivationToken = cancelledToken, ServerObservedCancel = true, Recovered = true }));
            return;
        }

        var active = denied ? holderProxy.Service.HoldAsync().AsTask() : null;
        try
        {
            if (active is not null)
                await service.Entered.Task.WaitAsync(token);
            await BatchAsync(WarmPerWorker);
            int calls = Concurrency * MeasuredPerWorker;
            int beforeReport = denied ? outcomes.Rejected : outcomes.Succeeded;
            int beforeHandlers = service.HandlerEntries;
            int beforeSelector = selector.Calls;
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await BatchAsync(MeasuredPerWorker);
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
            int count = (denied ? outcomes.Rejected : outcomes.Succeeded) - beforeReport;
            int selections = selector.Calls - beforeSelector;
            Check(!selector.Invalid && selections == (partitioned ? calls : 0), "public selector context identity or counts changed");
            Check(count == calls && outcomes.Complete && service.HandlerEntries - beforeHandlers == (denied ? 0 : calls),
                "measurement requires one physical outcome per call and the expected handler count");
            if (active is not null)
            {
                Check(!active.IsCompleted && server.ActiveCallCountForDiagnostics == 1, "holder did not retain its permit");
                service.Release.TrySetResult();
                Check(await active.WaitAsync(token) == 42, "holder reply changed");
                while (server.ActiveCallCountForDiagnostics != 0)
                    await Task.Delay(1, token);
            }
            Check(await proxy.Service.TryAsync(42) == 42 && outcomes.Complete &&
                Session(caller) == first && Session(holder) == second, "expected same-session recovery");
            Console.WriteLine(JsonSerializer.Serialize(new { Mode = args[0], Runtime = Environment.Version.ToString(),
                Calls = calls, WireReports = count, MeasuredServiceCalls = denied ? 0 : calls,
                BPerRpc = bytes / (double)calls, ContextComponentBytes = ComponentBytes(), SelectorCalls = selections, Recovered = true }));
        }
        finally { service.Release.TrySetResult(); }

        async Task BatchAsync(int perWorker)
        {
            var workers = new Task[Concurrency];
            for (int i = 0; i < Concurrency; i++)
                workers[i] = RunWorkerAsync(i, perWorker);
            await Task.WhenAll(workers).WaitAsync(token);
        }

        async Task RunWorkerAsync(int index, int count)
        {
            for (int i = 0; i < count; i++)
            {
                try
                {
                    int value = await proxy.Service.TryAsync(index);
                    Check(!denied && value == index, "unexpected service success");
                }
                catch (SharpLinkException ex) when (denied && ex.Code == SharpLinkErrorCode.ResourceExhausted &&
                    ex.DetailCode == Detail && ex.Message == Message) { }
            }
        }
    }

    private static double ComponentBytes()
    {
        AllocateContext();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 512; i++)
            AllocateContext();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / 512d;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateContext()
        => GC.KeepAlive(new SharpLinkAdmissionContext(1, 1, RpcMethodKind.Unary, "context-control", null, null));

    private sealed class SelectorWitness
    {
        private SharpLinkAdmissionContext? _last;
        private int _calls, _invalid;
        internal int Calls => Volatile.Read(ref _calls);
        internal bool Invalid => Volatile.Read(ref _invalid) != 0;

        internal string Observe(SharpLinkAdmissionContext ctx)
        {
            var prior = Interlocked.Exchange(ref _last, ctx);
            if (ctx.MethodKind != RpcMethodKind.Unary || ctx.ContractId == 0 || ctx.MethodId == 0 ||
                string.IsNullOrEmpty(ctx.ConnectionId) ||
                (prior is not null && (ReferenceEquals(prior, ctx) || prior.ConnectionId != ctx.ConnectionId ||
                    prior.ContractId != ctx.ContractId || prior.MethodId != ctx.MethodId)))
                Interlocked.Increment(ref _invalid);
            Interlocked.Increment(ref _calls);
            return "fixed-known-tenant";
        }
    }
}
