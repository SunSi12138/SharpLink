using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LogicalFailureOrCancellationSettlesBothDirectionsOnce(bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var pipe = "n5-observed-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in").Build();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Counter(1)
        {
            Nested = async (_, _) =>
            {
                entered.TrySetResult();
                if (cancel) await release.Task.WaitAsync(ct);
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Private handler detail.");
            }
        };
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(handler, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.OpenSessionAsync("out", ct);
        var proxy = session.GetProxy<INodeV5Counter>();
        using var parent = new Activity("parent").Start();
        var source = NodeTelemetry.ActivitySource;
        var spans = new ConcurrentQueue<Activity>();
        var inbound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                spans.Enqueue(activity);
                if (activity.Kind == ActivityKind.Server) inbound.TrySetResult();
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name is "rpc.calls" or "rpc.duration"
                    or "rpc.attempts" or "rpc.active.leases") owner.EnableMeasurementEvents(instrument);
            }
        };
        var records = new ConcurrentQueue<string>();
        long active = 0;
        static string Signature(string name, IEnumerable<KeyValuePair<string, object?>> tags)
        {
            var dimensions = tags.ToDictionary(p => p.Key, p => p.Value);
            if (dimensions.Count != (name == "rpc.attempts" ? 5 : 4) || dimensions["rpc.kind"] is not "Unary")
                return "invalid dimensions";
            return $"{name}/{dimensions["rpc.direction"]}/{dimensions["transport.role"]}/" +
                $"{dimensions["rpc.outcome"]}/{dimensions.GetValueOrDefault("rpc.stage")}";
        }
        meter.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == "rpc.active.leases") Interlocked.Add(ref active, value);
            else records.Enqueue(value == 1 ? Signature(instrument.Name, tags.ToArray()) : "invalid counter");
        });
        meter.SetMeasurementEventCallback<double>((instrument, seconds, tags, _) =>
            records.Enqueue(double.IsFinite(seconds) && seconds >= 0 ? Signature(instrument.Name, tags.ToArray()) : "invalid duration"));
        meter.Start();
        var pending = proxy.Add(41, caller.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            if (cancel)
            {
                await caller.CancelAsync();
                await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            }
            else await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.ResourceExhausted);
            await inbound.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Check(!cancel || active == 1 && server.AdmissionSnapshot.Active == 1, "Cancellation returned a physical lease early.");
            Verify();
        }
        finally { release.TrySetResult(); }
        while (Volatile.Read(ref active) != 0 || server.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        Verify();

        void Verify()
        {
            var result = cancel ? "cancelled" : "capacity";
            string[] expected = [$"rpc.calls/inbound/listener/{result}/", $"rpc.calls/outbound/dialer/{result}/",
                $"rpc.attempts/outbound/dialer/{result}/submitted"];
            Check(records.Order().SequenceEqual(expected.Concat(
                [$"rpc.duration/inbound/listener/{result}/", $"rpc.duration/outbound/dialer/{result}/"]).Order()),
                $"Wrong terminal counts or dimensions: {string.Join(", ", records)}");
            Check(spans.Select(a => Signature(a.OperationName + "s", a.TagObjects)).Order().SequenceEqual(expected.Order()) &&
                spans.All(a => a.Status == ActivityStatusCode.Error && a.StatusDescription == null),
                "Activity and meter outcomes differ or expose error detail.");
            var call = spans.Single(a => a.OperationName == "rpc.call" && a.Kind == ActivityKind.Client);
            foreach (var span in spans)
            {
                var incoming = span.Kind == ActivityKind.Server;
                var stage = incoming ? "Execute" : cancel ? "AwaitReply" : "RemoteReply";
                CheckFailureEvent(span, cancel ? SharpLinkErrorCode.Cancelled : SharpLinkErrorCode.ResourceExhausted,
                    stage, cancel ? "caller" : incoming ? "application" : "remote", cancel,
                    alternateStage: cancel && !incoming ? "Write" : null);
            }
            Check(Activity.Current == parent && call.ParentSpanId == parent.SpanId &&
                spans.Single(a => a.OperationName == "rpc.attempt").ParentSpanId == call.SpanId,
                "The logical call or physical attempt lost its local parent.");
        }
    }

    [Test]
    [NotInParallel]
    public async Task DisabledNodeTelemetryDoesNotAllocateAfterWarmup()
    {
        // TUnit installs observers to produce the test report. Measure the
        // disabled path before the test framework starts in a fresh process.
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { Path.Combine(BuildPaths.Output("SharpLink.NodeTelemetryProbe"), "SharpLink.NodeTelemetryProbe.dll") }
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Telemetry worker failed to start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var output = await stdout;
            Check(process.ExitCode == 0 && output.Trim() == "disabled calls=20000 bytes=0",
                $"Disabled telemetry probe exited {process.ExitCode}: {output} {await stderr}");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    [Test]
    [NotInParallel]
    public async Task RetirementObservationDoesNotCapturePublisherContext()
    {
        var publisher = new AsyncLocal<object?>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name == "rpc.retirement.duration")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<double>((_, _, _, _) => observed.TrySetResult(publisher.Value != null));
        meter.Start();
        publisher.Value = new object();
        try
        {
            NodeTelemetry.ObserveRetirement(release.Task);
            Check(publisher.Value != null && !observed.Task.IsCompleted, "Publication context or timing changed.");
        }
        finally { publisher.Value = null; }
        release.SetResult();
        Check(!await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            "A deferred retirement measurement retained the publisher's execution context.");
    }

    [Test]
    [NotInParallel]
    public void DescriptorChurnKeepsMethodKindLabelsBounded()
    {
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name == "rpc.calls")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        var kinds = new HashSet<string>();
        int valid = 0;
        meter.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (value != 1 || tags.Length != 4) return;
            string? kind = null;
            foreach (var tag in tags)
            {
                switch (tag.Key, tag.Value)
                {
                    case ("rpc.kind", string shape): kind = shape; break;
                    case ("rpc.direction", "outbound"):
                    case ("transport.role", "dialer"):
                    case ("rpc.outcome", "ok"): break;
                    default: return;
                }
            }
            if (kind == null) return;
            kinds.Add(kind);
            ++valid;
        });
        meter.Start();
        const int count = 20_000;
        for (int i = 0; i < count; ++i)
        {
            // Schema channels can supply raw descriptors, including unknown
            // shape bytes. Neither identifiers nor numeric enum text are labels.
            var method = new RpcMethodDescriptor { ContractId = i + 1, MethodId = count - i, Kind = (RpcMethodKind)(i & 255) };
            NodeTelemetry.Begin(false, method, PeerTransportRole.Dialer)!.Complete();
        }
        Check(valid == count && kinds.SetEquals(["Unary", "OneWay", "ClientStreaming", "ServerStreaming", "DuplexStreaming", "Unknown"]),
            $"Observed {kinds.Count} shape labels across {valid} valid calls.");
    }
}
